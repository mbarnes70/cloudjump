using System.Diagnostics;
using System.Net;
using System.Text;

namespace CloudJump.Voice;

/// <summary>A spawned OS process, abstracted so tests can fake the server.</summary>
public interface IProcessHandle : IDisposable
{
    bool HasExited { get; }

    int ExitCode { get; }

    /// <summary>Lines written by the process to stdout/stderr (best effort).</summary>
    event Action<string>? OutputLine;
}

/// <summary>Starts OS processes; abstracted so tests never spawn a real server.</summary>
public interface IProcessLauncher
{
    IProcessHandle Start(ProcessStartInfo startInfo);
}

/// <summary>The production launcher over <see cref="Process"/>.</summary>
public sealed class DefaultProcessLauncher : IProcessLauncher
{
    /// <inheritdoc/>
    public IProcessHandle Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{startInfo.FileName}'.");
        return new DefaultProcessHandle(process);
    }

    private sealed class DefaultProcessHandle : IProcessHandle
    {
        private readonly Process _process;
        private volatile bool _exitedSeen;
        private volatile bool _disposed;

        public DefaultProcessHandle(Process process)
        {
            _process = process;

            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) => _exitedSeen = true;

            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    Raise(e.Data);
                }
            };
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    Raise(e.Data);
                }
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public bool HasExited => _exitedSeen || _disposed || SafeHasExited();

        private bool SafeHasExited()
        {
            try { return _process.HasExited; }
            catch (InvalidOperationException) { return true; }
            catch { return true; }
        }

        public int ExitCode
        {
            get
            {
                try { return _process.ExitCode; }
                catch { return -1; }
            }
        }

        public event Action<string>? OutputLine;

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5000);
                }
            }
            catch
            {
                // best effort: the process may have died between the check and the kill
            }
            finally
            {
                _disposed = true;
                _process.Dispose();
            }
        }

        private void Raise(string line)
        {
            try { OutputLine?.Invoke(line); }
            catch { /* subscriber must not break the pipe */ }
        }
    }
}

/// <summary>Raised when the server process exits before Stop() was called.</summary>
public sealed class WhisperServerCrashedEventArgs : EventArgs
{
    public WhisperServerCrashedEventArgs(int exitCode, string lastOutput)
    {
        ExitCode = exitCode;
        LastOutput = lastOutput;
    }

    /// <summary>The process exit code (meaningless until HasExited settles).</summary>
    public int ExitCode { get; }

    /// <summary>The last captured output line, for diagnostics.</summary>
    public string LastOutput { get; }
}

/// <summary>
/// Owns the whisper.cpp server process (DESIGN.md §6.5): spawns it with the
/// configured executable + arguments, polls its health endpoint until it is
/// ready, and kills the whole process tree on shutdown. The server is expected
/// to bind to 127.0.0.1 only; every request this manager issues is guarded to
/// loopback (no redirects, no proxy).
///
/// Unit tests inject <see cref="IProcessLauncher"/> and run against a fake
/// HttpListener "server" — no real whisper.cpp binary is needed.
/// </summary>
public sealed class WhisperServerManager : IAsyncDisposable
{
    private static readonly Uri HealthPath = new("/health", UriKind.Relative);

    private readonly VoiceConfig _config;
    private readonly IProcessLauncher _launcher;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly object _gate = new();
    private readonly StringBuilder _outputLog = new();
    private readonly int _pollIntervalMs;

    private IProcessHandle? _process;
    private volatile bool _disposed;

    /// <summary>Creates a manager over the production launcher (one client per manager).</summary>
    public WhisperServerManager(VoiceConfig config, IProcessLauncher? launcher = null, int pollIntervalMs = 200)
        : this(config, launcher, LoopbackHttpClientFactory.Create(config.BaseUrl), pollIntervalMs)
    {
        _ownsClient = true;
    }

    /// <summary>Creates a manager over an injected HttpClient (tests).</summary>
    public WhisperServerManager(VoiceConfig config, IProcessLauncher? launcher, HttpClient client, int pollIntervalMs = 200)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ownsClient = false;
        _pollIntervalMs = pollIntervalMs;
        _launcher = launcher ?? new DefaultProcessLauncher();

        var error = config.Validate();
        if (error != VoiceConfigError.None)
        {
            throw new ArgumentException($"Voice config invalid: {error}.", nameof(config));
        }
    }

    /// <summary>True once the health endpoint answered and the process is still running.</summary>
    public bool IsReady { get; private set; }

    /// <summary>The loopback URL the server is served from.</summary>
    public Uri BaseUrl => _config.BaseUrl;

    /// <summary>Raised when the server process exits while not shutting down.</summary>
    public event EventHandler<WhisperServerCrashedEventArgs>? Crashed;

    /// <summary>
    /// P2-38: composes the <c>whisper-server.exe</c> command line. Long-form
    /// flags only — the server rejects the short <c>-ip</c>/<c>-p</c> forms.
    /// Host is always loopback (never off-box); the inference path defaults to
    /// <see cref="WhisperEndpoints.Transcriptions"/>, the exact path
    /// <see cref="WhisperSttClient"/> posts to.
    /// </summary>
    public static string BuildServerArguments(string modelPath, int port, string inferencePath = WhisperEndpoints.Transcriptions)
    {
        ArgumentNullException.ThrowIfNullOrWhiteSpace(modelPath);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be 1..65535.");
        }

        // Loopback only: IPAddress.Loopback is always 127.0.0.1, never off-box.
        return $"-m \"{modelPath}\" --host {IPAddress.Loopback} --port {port} --inference-path {inferencePath}";
    }

    /// <summary>Starts the server and blocks (async) until the health endpoint answers or the startup timeout elapses. Returns true when ready.</summary>
    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsReady)
        {
            return true;
        }

        lock (_gate)
        {
            if (_process is not null)
            {
                return IsReady; // another StartAsync is in flight
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = _config.ServerExecutablePath,
                Arguments = _config.ServerArguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            _process = _launcher.Start(startInfo);
            _process.OutputLine += OnOutputLine;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(_config.StartupTimeoutSeconds);
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            if (IsProcessGone)
            {
                return false;
            }

            if (await ProbeHealthAsync(cancellationToken).ConfigureAwait(false))
            {
                IsReady = true;
                return true;
            }

            try { await Task.Delay(_pollIntervalMs, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        return false;
    }

    /// <summary>Stops the server process tree. Safe to call repeatedly; called by DisposeAsync.</summary>
    public void Stop()
    {
        IProcessHandle? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }

        if (process is not null)
        {
            process.OutputLine -= OnOutputLine;
            process.Dispose(); // kills the entire process tree
        }

        IsReady = false;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        if (_ownsClient)
        {
            _client.Dispose();
        }

        await Task.CompletedTask.ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private bool IsProcessGone
    {
        get
        {
            lock (_gate)
            {
                return _process is null || _process.HasExited;
            }
        }
    }

    private void OnOutputLine(string line)
    {
        lock (_gate)
        {
            if (_outputLog.Length > 64 * 1024)
            {
                _outputLog.Clear();
            }

            _outputLog.AppendLine(line);
        }

        try
        {
            lock (_gate)
            {
                if (_process is { HasExited: true } p)
                {
                    Crashed?.Invoke(this, new WhisperServerCrashedEventArgs(p.ExitCode, LastOutputCore()));
                }
            }
        }
        catch
        {
            // event failures must not break the pipe reader
        }
    }

    private string LastOutputCore()
    {
        string text = _outputLog.ToString();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[^1] : string.Empty;
    }

    /// <summary>Single health probe. Any failure (connection refused, timeout) counts as not-ready.</summary>
    private async Task<bool> ProbeHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, HealthPath);
            // Explicit assert before the socket is opened: loopback only, ever.
            var target = new Uri(BaseUrl, HealthPath);
            LoopbackGuard.EnsureLoopback(target, "server health probe");

            using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            // Connection refused / timeout / cancelled — all just "not ready yet"
            // unless the caller cancelled outright.
            return false;
        }
    }
}
