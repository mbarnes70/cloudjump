using System.Threading.Channels;
using System.Text;
using CloudJump.Mcp.Server;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// In-process test harness for <see cref="McpServer"/>. Pipes the server's
/// TextReader/TextWriter through in-memory channels so the FULL loop
/// (stdin -> dispatch -> stdout) is driven without spawning a process.
/// Tests feed JSON-RPC lines with <see cref="SendAsync"/> /
/// <see cref="SendNoResponseAsync"/> and inspect captured stdout.
/// </summary>
public sealed class ServerHarness
{
    private readonly Channel<string> _input;
    private readonly Channel<string> _responses;
    private readonly List<string> _allStdoutLines;
    private readonly CtsShutdown _shutdown;

    private ServerHarness(Channel<string> input, Channel<string> responses,
        McpServer server, Task runTask, CtsShutdown shutdown)
    {
        _input = input;
        _responses = responses;
        _allStdoutLines = new List<string>();
        _shutdown = shutdown;
        Server = server;
        RunTask = runTask;
    }

    /// <summary>The server under test.</summary>
    public McpServer Server { get; }

    /// <summary>Task running the server loop; completes on EOF or cancellation.</summary>
    public Task RunTask { get; }

    /// <summary>Shutdown token the server's read loop is bound to.</summary>
    public CancellationToken Shutdown => _shutdown.Token;

    /// <summary>
    /// Creates a harness around a server with the given tools registered
    /// through the real <see cref="McpToolRegistry"/>.
    /// </summary>
    public static Task<ServerHarness> CreateAsync(IEnumerable<IMcpTool> tools)
    {
        var registry = new McpToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }

        var server = new McpServer(registry, "0.1.0");
        var input = Channel.CreateUnbounded<string>();
        var responses = Channel.CreateUnbounded<string>();
        var shutdown = new CtsShutdown();

        var reader = new PipedTextReader(input.Reader);
        var writer = new PipedTextWriter(responses.Writer);
        Task runTask = server.RunAsync(reader, writer, shutdown.Token);

        return Task.FromResult(new ServerHarness(input, responses, server, runTask, shutdown));
    }

    /// <summary>
    /// Sends one JSON-RPC line and waits for the response the server writes.
    /// Times out after 10s (test failure) if the server loop is dead.
    /// </summary>
    public async Task<string> SendAsync(string jsonLine)
    {
        _input.Writer.TryWrite(jsonLine);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string line = await _responses.Reader.ReadAsync(cts.Token).AsTask()
            .ConfigureAwait(false);
        _allStdoutLines.Add(line);
        return line;
    }

    /// <summary>
    /// Sends a line expected to produce NO response (valid notification, id-less
    /// unknown method, blank line). Returns the unexpectedly-captured line if
    /// one appears within the window; null when the server stayed silent
    /// (the expected behavior). Tests assert the result is null when they mean
    /// "no response".
    /// </summary>
    public async Task<string?> SendNoResponseAsync(string jsonLine)
    {
        _input.Writer.TryWrite(jsonLine);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            string line = await _responses.Reader.ReadAsync(cts.Token).AsTask()
                .ConfigureAwait(false);
            _allStdoutLines.Add(line);
            return line; // unexpected response; caller asserts it is null
        }
        catch (OperationCanceledException)
        {
            return null; // no response within the window: expected
        }
    }

    /// <summary>
    /// All lines written to the server's stdout so far (in order). For the
    /// purity invariant: every line must be a valid JSON-RPC message.
    /// </summary>
    public IReadOnlyList<string> StdoutLines => _allStdoutLines;

    /// <summary>Closes stdin to the server (EOF -> clean shutdown).</summary>
    public void CompleteInput() => _input.Writer.Complete();

    /// <summary>Cancels the shutdown token (server exits cleanly mid-read).</summary>
    public void CancelShutdown() => _shutdown.Cancel();

    /// <summary>
    /// Awaits the server loop's exit. A per-request fault must never surface
    /// here — if RunTask throws, the loop itself died (test failure).
    /// </summary>
    public Task WaitForExitAsync() => RunTask;

    private sealed class CtsShutdown
    {
        private readonly CancellationTokenSource _cts = new();
        public CancellationToken Token => _cts.Token;
        public void Cancel() => _cts.Cancel();
    }

    /// <summary>TextReader serving lines from a channel; channel-complete = EOF.</summary>
    private sealed class PipedTextReader(ChannelReader<string> reader) : TextReader
    {
        // Only the cancellation-aware ReadLineAsync is used by McpServer; the
        // remaining abstract TextReader members are stubbed out (never called).
        public override int Peek() => -1;
        public override int Read() => -1;
        public override int Read(char[] buffer, int index, int count) => 0;
        public override int ReadBlock(char[] buffer, int index, int count) => 0;
        public override string? ReadLine() => null;
        public override string ReadToEnd() => string.Empty;

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await reader.ReadAsync(cancellationToken).AsTask().ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null; // EOF
            }
        }
    }

    /// <summary>TextWriter that pushes each written line into the capture channel.</summary>
    private sealed class PipedTextWriter(ChannelWriter<string> writer) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => _line.Append(value);

        public override void Write(string? value)
        {
            if (!string.IsNullOrEmpty(value)) _line.Append(value);
        }

        public override void WriteLine(string? value)
        {
            if (value is not null) _line.Append(value);
            writer.TryWrite(_line.ToString());
            _line.Clear();
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken)
        {
            if (value.Length > 0) _line.Append(value.Span.ToString());
            writer.TryWrite(_line.ToString());
            _line.Clear();
            return Task.CompletedTask;
        }

        public override void Flush() { }
    }
}
