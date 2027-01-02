using System.Diagnostics;
using System.Net;
using System.Text;

namespace CloudJump.Voice;

/// <summary>A spawned OS process, abstracted so tests can fake the server.</summary>
public interface IProcessHandle : IDisposable
{
    bool HasExited { get; }

    int ExitCode { get; }

    /// <summary>
    /// OS process id. Recorded by <see cref="WhisperServerManager.Detach"/> so
    /// a server left running after detach can be found by a later cleanup path
    /// (CJ-P2-13R).
    /// </summary>
    int ProcessId { get; }

    /// <summary>Lines written by the process to stdout/stderr (best effort).</summary>
    event Action<string>? OutputLine;

    /// <summary>
    /// Raised when the process exits — even if no further output line follows.
    /// CJ-P2-13R: silent-exit detection. The output-driven crash path alone can
    /// never observe a process that exits quietly; this event can.
    /// </summary>
    event Action? Exited;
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

        // CJ-P2-13R(e): containment. The process WE SPAWN is put into a job
        // object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE immediately, so it
        // cannot outlive CloudJump: if the app crashes or is killed, the OS
        // reaps the job handle and the kernel terminates the server (1-3 GB)
        // with it. Assignment happens before this call returns, i.e. before
        // the manager (or anything else) can let the process walk away.
        //
        // Deliberate scope: ONLY processes spawned through this launcher are
        // job-assigned. Servers adopted via the probe-before-spawn /
        // adopt-or-start path (WhisperServerManager.StartAsync) were already
        // running and may have been started independently by the user — they
        // never pass through here, so they are never contained, and killing
        // them on CloudJump exit would destroy a server the user started on
        // their own. (The "duplicate" process the adopt-or-start launch spawns
        // IS contained like any other; it typically exits by itself on "port
        // in use".)
        //
        // Best effort: if job creation/assignment fails — or the process
        // already exited before assignment (a fast-exiting duplicate) — the
        // launch still succeeds, falling back to the pre-CJ-P2-13R behaviour
        // rather than refusing to start voice at all.
        IntPtr job = IntPtr.Zero;
        try
        {
            job = ProcessJobObject.CreateKillOnCloseJob();
            if (job != IntPtr.Zero && !process.HasExited)
            {
                ProcessJobObject.Assign(job, process.Handle);
            }
        }
        catch
        {
            // Containment must never be the reason a launch fails.
        }

        return new DefaultProcessHandle(process, job);
    }

    private sealed class DefaultProcessHandle : IProcessHandle
    {
        private readonly Process _process;
        private readonly int _processId;
        private readonly IntPtr _jobHandle;
        private volatile bool _exitedSeen;
        private volatile bool _disposed;

        public DefaultProcessHandle(Process process, IntPtr jobHandle)
        {
            _process = process;
            _processId = process.Id;
            _jobHandle = jobHandle;

            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) =>
            {
                _exitedSeen = true;
                RaiseExited();
            };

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

        /// <inheritdoc/>
        public int ProcessId => _processId;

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

        /// <inheritdoc/>
        public event Action? Exited;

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
                // CJ-P2-13R(e): closing the job handle terminates anything
                // still alive inside it (KILL_ON_JOB_CLOSE) — a backstop for
                // tree members the explicit kill missed. If CloudJump itself
                // dies without running Dispose, the OS reaps the handle and
                // the same kill-on-close fires, so the server never orphans.
                ProcessJobObject.Close(_jobHandle);
            }
        }

        private void Raise(string line)
        {
            try { OutputLine?.Invoke(line); }
            catch { /* subscriber must not break the pipe */ }
        }

        private void RaiseExited()
        {
            try { Exited?.Invoke(); }
            catch { /* subscriber must not break the exit notification */ }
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
    private volatile bool _startInProgress;
    private volatile bool _detached;

    /// <summary>
    /// CJ-P2-13R(b): one-shot guard so a single crash is reported at most once
    /// per spawned process generation (0 = unreported, 1 = reported; accessed
    /// through <see cref="Interlocked"/>). Reset on every fresh launch in
    /// <see cref="StartAsync"/> so a retry can report its own crash. Both the
    /// output-line path and the exit-event path funnel through
    /// <see cref="TryReportCrash"/>, so a crash observed by both never
    /// double-fires.
    /// </summary>
    private int _crashReported;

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

    /// <summary>
    /// Backing flag for <see cref="IsReady"/>: set once the health endpoint
    /// has answered. Readiness itself is computed (CJ-P2-13) so it can never
    /// go stale — see <see cref="IsReady"/>.
    /// </summary>
    private volatile bool _ready;

    /// <summary>
    /// True when the health endpoint answered AND the server is actually still
    /// alive. CJ-P2-13 (stale IsReady): readiness is computed on every read by
    /// re-checking the live process handle, so a server that crashed or was
    /// stopped after a successful start flips to false — a one-shot flag can
    /// never keep reporting ready for a dead process. A detached manager (the
    /// Test button leaves the server running for the session) keeps reporting
    /// the last health result: it no longer owns the process to re-check.
    /// </summary>
    public bool IsReady => _ready && (_detached || !IsProcessGone);

    /// <summary>
    /// Detailed diagnostic from the last <see cref="StartAsync"/> attempt.
    /// Null when the server is ready or no start has been attempted.
    /// Contains the process exit code, stderr tail, and a human-readable reason
    /// (e.g. missing VC++ runtime, port in use, model load timeout).
    /// </summary>
    public string? LastStartFailure { get; private set; }

    /// <summary>
    /// Last ~10 lines of the server's stdout/stderr, for diagnostic display.
    /// </summary>
    public string? LastOutputTail { get; private set; }

    /// <summary>
    /// CJ-P2-13R(d): pid of the server process <see cref="Detach"/> left
    /// running; <c>null</c> until a live process has been detached. Detach
    /// intentionally keeps the server alive (the STT Test button leaves it for
    /// the session), so without this record a later cleanup path — next
    /// startup, uninstall, or an explicit API — would have nothing to point at
    /// when hunting the orphaned 1-3 GB whisper server.
    /// </summary>
    public int? DetachedServerPid { get; private set; }

    /// <summary>The loopback URL the server is served from.</summary>
    public Uri BaseUrl => _config.BaseUrl;

    /// <summary>Raised when the server process exits while not shutting down.</summary>
    public event EventHandler<WhisperServerCrashedEventArgs>? Crashed;

    /// <summary>
    /// The exit code for STATUS_DLL_NOT_FOUND (0xC0000135), which occurs when
    /// a native dependency (e.g. VC++ runtime DLLs) is missing at process load.
    /// </summary>
    private const int DllNotFoundExitCode = unchecked((int)0xC0000135); // -1073741515

    /// <summary>
    /// Pure function: decodes a known process exit code into a human-readable
    /// diagnostic hint, or <c>null</c> if the code is not recognized.
    /// <para>
    /// Designed to be unit-testable without spawning any process.
    /// </para>
    /// </summary>
    /// <param name="exitCode">The process exit code (e.g. from <see cref="IProcessHandle.ExitCode"/>).</param>
    /// <returns>A user-facing hint string, or <c>null</c> if no specific hint is known.</returns>
    public static string? DecodeExitCode(int exitCode)
    {
        return exitCode == DllNotFoundExitCode
            ? "Missing Visual C++ runtime DLLs (0xC0000135). Install the VC++ 2015-2022 x64 redistributable, or reinstall CloudJump (the installer bundles the runtime)."
            : null;
    }

    /// <summary>
    /// Returns a formatted hint suffix for <see cref="LastStartFailure"/> messages.
    /// Returns <c>string.Empty</c> if no hint is known for the exit code.
    /// </summary>
    private static string DecodeHint(int exitCode)
    {
        var hint = DecodeExitCode(exitCode);
        return string.IsNullOrEmpty(hint) ? string.Empty : $" — {hint}";
    }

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

    /// <summary>
    /// Starts the server and blocks (async) until the health endpoint answers or the
    /// startup timeout elapses. Returns true when ready.
    /// <para>
    /// Adopt-or-start semantics (RM-0.2.0 D1): a healthy whisper server that is
    /// ALREADY listening on the configured port is adopted rather than rejected.
    /// The spawned duplicate typically exits immediately when the port is in use;
    /// the loop therefore probes <c>/health</c> on every iteration (including the
    /// first) and treats ANY answering endpoint as success, even when the process
    /// this manager spawned is no longer alive.
    /// </para>
    /// <para>
    /// Fail-closed and retry-safe (RM-0.2.0 D1): a failed start (process died
    /// before the port ever answered, startup timeout, caller cancellation) must
    /// not poison later attempts. The retry guard is therefore the explicit
    /// <c>_startInProgress</c> flag — not a leftover <see cref="_process"/> — so a
    /// failed start can be followed by a fresh launch ("Enable Voice" clicked
    /// again) while the failed handle is kept only for late <see cref="Crashed"/>
    /// diagnostics until it is replaced or stopped.
    /// </para>
    /// </summary>
    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsReady)
        {
            LastStartFailure = null;
            LastOutputTail = null;
            return true;
        }

        IProcessHandle? process;
        lock (_gate)
        {
            // An in-flight start is already spawning/polling; do not double-launch.
            if (_startInProgress)
            {
                return IsReady;
            }

            // Detach any previous (failed/dead) handle's output/exit hooks
            // before re-launching; it stays referenced only until it is
            // replaced so late output can still raise the crash diagnostic.
            if (_process is { } previous)
            {
                previous.OutputLine -= OnOutputLine;
                previous.Exited -= OnProcessExited;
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
            try
            {
                process = _launcher.Start(startInfo);
            }
            catch (Exception ex)
            {
                // Process launch failed (e.g. missing VC++ runtime, exe not found).
                _startInProgress = false;
                LastStartFailure = $"could not start '{_config.ServerExecutablePath}': {ex.Message} (missing native dependency? ensure the Visual C++ Redistributable 2015-2022 is installed).";
                LastOutputTail = string.Empty;
                return false;
            }
            _process = process;
            process.OutputLine += OnOutputLine;
            // CJ-P2-13R(b): observe the process's actual exit — a silent exit
            // (no further output line) must still be reported as a crash.
            process.Exited += OnProcessExited;
            // Fresh process generation → fresh crash-report one-shot.
            _crashReported = 0;
            _startInProgress = true;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(_config.StartupTimeoutSeconds);
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            // Adopt-or-start: probe health FIRST. A healthy endpoint that is
            // already bound to the port (one we did not spawn, or one that
            // answered while our duplicate exited on "port in use") must be
            // adopted, not rejected.
            if (await ProbeHealthAsync(cancellationToken).ConfigureAwait(false))
            {
                _startInProgress = false;
                // Adopt-or-start: if the process we spawned is already gone but
                // something else healthy answers the port (the "adopt" case),
                // readiness is port-based — do not tie it to the dead handle.
                _detached |= IsProcessGone;
                _ready = true;
                LastStartFailure = null;
                LastOutputTail = null;
                return true;
            }

            // Only fail when the spawned process is gone AND nothing is answering
            // the port yet. The failed handle is kept (not disposed) so late output
            // still raises Crashed; _startInProgress is cleared so the next call
            // re-launches instead of returning the stale IsReady == false.
            if (IsProcessGone)
            {
                _startInProgress = false;
                _ready = false;
                var code = 0;
                string tail = "";
                lock (_gate)
                {
                    if (_process is { } p)
                    {
                        code = p.ExitCode;
                        tail = LastOutputCore();
                    }
                }
                LastStartFailure = $"server process exited before it became ready (exit code {code}); last output: '{tail}'{DecodeHint(code)}.";
                LastOutputTail = tail;
                return false;
            }

            try { await Task.Delay(_pollIntervalMs, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                _startInProgress = false;
                _ready = false;
                LastStartFailure = "server start cancelled by caller.";
                LastOutputTail = LastOutputCore();
                return false;
            }
        }

        // Startup timeout elapsed without a healthy endpoint (or the caller
        // cancelled). Clear the in-flight flag so the next attempt is not poisoned.
        _startInProgress = false;
        _ready = false;
        LastStartFailure = $"server did not answer /health within {_config.StartupTimeoutSeconds}s (model load in progress on a slow machine?).";
        LastOutputTail = LastOutputCore();
        return false;
    }

    /// <summary>
    /// RM-0.2.0 D2: a single bounded health probe against a whisper endpoint
    /// (<c>GET /health</c>) — the same egress rules the manager uses. Exposed so
    /// the App's "Test" button can probe a configured endpoint without spawning a
    /// process. Reuses <see cref="LoopbackHttpClientFactory"/> + the loopback guard,
    /// so STT egress never leaves the box. Never throws: any failure is returned as
    /// a human-readable error string.
    /// </summary>
    /// <param name="baseUrl">Loopback base URL of the endpoint to test.</param>
    /// <param name="timeout">Whole-probe bound (default 5 s); the caller's test button wants it ≤ 5 s.</param>
    /// <returns><c>(Healthy, Error)</c> — Healthy is true only when /health answered 2xx within the bound.</returns>
    public static async Task<(bool Healthy, string? Error)> ProbeEndpointHealthAsync(Uri baseUrl, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        try
        {
            // Fail-closed: refuse to probe anything that is not loopback HTTP.
            LoopbackGuard.EnsureLoopback(baseUrl, "STT endpoint test");
            using var client = LoopbackHttpClientFactory.Create(baseUrl);
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, HealthPath);
            using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return (true, null);
            }

            return (false, $"/health answered HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }
        catch (TaskCanceledException)
        {
            return (false, "no response within the timeout (is the server running?).");
        }
        catch (InvalidOperationException ex)
        {
            // Non-loopback target (the guard). Surface it rather than throw.
            return (false, ex.Message);
        }
        catch (Exception ex)
        {
            // Connection refused / reset / DNS — all just "endpoint unreachable."
            return (false, $"health probe failed: {ex.Message}");
        }
    }

    /// <summary>Stops the server process tree. Safe to call repeatedly; called by DisposeAsync.</summary>
    public void Stop()
    {
        IProcessHandle? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            _startInProgress = false;
        }

        if (process is not null)
        {
            process.OutputLine -= OnOutputLine;
            // CJ-P2-13R(b): an intentional stop is not a crash — the exit our
            // own Kill() causes must never raise Crashed, so the handler comes
            // off before the tree is terminated.
            process.Exited -= OnProcessExited;
            process.Dispose(); // kills the entire process tree
        }

        _ready = false;
        _detached = false;
    }

    /// <summary>
    /// Stops managing the server process WITHOUT killing it (the server keeps running).
    /// Used by the STT Test button when it auto-starts the bundled server:
    /// the test spawns the server, verifies it works, then calls Detach() so the
    /// process survives for the user's session (adopted by the next Enable Voice).
    /// Safe to call repeatedly; called by DisposeAsync unless Detach() was invoked first.
    /// </summary>
    public void Detach()
    {
        lock (_gate)
        {
            if (_process is { } process)
            {
                process.OutputLine -= OnOutputLine;
                // Whatever happens to the server from here on is no longer
                // ours to report or to kill on shutdown — take the exit
                // handler off so a later death cannot raise Crashed.
                process.Exited -= OnProcessExited;
                // CJ-P2-13R(d): record the pid of the server we are leaving
                // running so a later cleanup path (next startup, uninstall,
                // explicit API) can find and kill an orphan. The pid is kept
                // even across repeated detaches/stops.
                DetachedServerPid = process.ProcessId;
                _process = null;
            }

            _startInProgress = false;
            // The manager no longer owns the process, so IsReady's computed
            // process check must not run against a null handle: mark detached
            // and keep the last health result (the server keeps serving).
            _detached = true;
        }
        // IsReady remains true (the server is still healthy on the port)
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
                    TryReportCrash(p);
                }
            }
        }
        catch
        {
            // event failures must not break the pipe reader
        }
    }

    /// <summary>
    /// CJ-P2-13R(b): the process exited — even if no further output line
    /// followed. The legacy crash path (<see cref="OnOutputLine"/>) can only
    /// observe a crash when the process emits another line after exiting; a
    /// silent exit (quiet crash, OOM kill, clean early return) used to go
    /// unreported. Wired in <see cref="StartAsync"/>, unwired in
    /// <see cref="Stop"/>/<see cref="Detach"/>.
    /// </summary>
    private void OnProcessExited()
    {
        try
        {
            lock (_gate)
            {
                // Report only while we still own a READY server that is now
                // gone:
                //  - an intentional Stop/Detach already unwired this handler,
                //    and _process is cleared under the lock, so an Exited
                //    racing our own Kill() cannot produce a phantom crash;
                //  - a process that dies BEFORE readiness is an expected
                //    outcome, not a crash: adopt-or-start spawns a duplicate
                //    that typically exits on "port in use" while the real
                //    server is adopted, and a pre-ready failure is reported
                //    synchronously via StartAsync → false + LastStartFailure.
                //    Firing Crashed there would be a false positive on the
                //    adopt path.
                if (_disposed || _detached || !_ready)
                {
                    return;
                }

                if (_process is { HasExited: true } p)
                {
                    TryReportCrash(p);
                }
            }
        }
        catch
        {
            // event failures must not break the process-exit notification
        }
    }

    /// <summary>
    /// Reports <see cref="Crashed"/> at most once per spawned process
    /// generation (CJ-P2-13R one-shot). Both the output-line path (output
    /// arriving after exit) and the exit-event path (silent exit) funnel
    /// through here, so a crash observed by both never double-fires. The flag
    /// is reset on every fresh launch in <see cref="StartAsync"/> so a retry
    /// can report its own crash. Caller must hold <see cref="_gate"/>.
    /// </summary>
    private void TryReportCrash(IProcessHandle process)
    {
        if (Interlocked.Exchange(ref _crashReported, 1) != 0)
        {
            return;
        }

        Crashed?.Invoke(this, new WhisperServerCrashedEventArgs(process.ExitCode, LastOutputCore()));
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
