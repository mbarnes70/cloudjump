using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain.Transport;
using CloudJump.Protocol;
using Xunit;

namespace CloudJump.Brain.Tests.Transport;

/// <summary>
/// In-memory log collector for test assertions.
/// </summary>
internal sealed class TestTransportLog : ITransportLog
{
    private readonly object _lock = new();
    private readonly List<string> _entries = new();

    public IReadOnlyList<string> Entries
    {
        get { lock (_lock) return _entries.ToArray(); }
    }

    public void Info(string message)
    {
        lock (_lock) _entries.Add($"INFO {message}");
    }

    public void Warn(string message)
    {
        lock (_lock) _entries.Add($"WARN {message}");
    }

    public void Error(string message, Exception? ex = null)
    {
        lock (_lock)
        {
            _entries.Add($"ERROR {message}");
            if (ex != null) _entries.Add($"ERROR detail: {ex.Message}");
        }
    }

    public int CountContaining(string needle)
    {
        lock (_lock) return _entries.Count(e => e.Contains(needle, StringComparison.Ordinal));
    }
}

/// <summary>
/// Real in-process WebSocket round-trip tests on an ephemeral loopback port
/// (server + client in the same process, 127.0.0.1 only, per the P1-6 task).
/// </summary>
public sealed class WebSocketTransportTests : IAsyncLifetime
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private BrainWebSocketServer? _server;
    private BrainWebSocketClient? _client;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_client is not null)
        {
            try { await _client.DisposeAsync(); } catch { }
            _client = null;
        }
        if (_server is not null)
        {
            try { await _server.DisposeAsync(); } catch { }
            _server = null;
        }
    }

    private async Task<Uri> StartServerAsync(TestTransportLog? log = null)
    {
        _server = new BrainWebSocketServer(port: 0, log: log);
        await _server.StartAsync();
        return new Uri($"ws://127.0.0.1:{_server.Port}/v1/session");
    }

    private async Task<BrainWebSocketClient> ConnectAsync(Uri url, ReconnectOptions? reconnect = null, ITransportLog? log = null)
    {
        _client = new BrainWebSocketClient(url: url, reconnectOptions: reconnect, log: log);
        await TestTimeouts.WithTimeout(_client.ConnectAsync(), TestTimeout, "connect timed out");
        return _client;
    }

    [Fact]
    public async Task Handshake_ServerRepliesCapabilities()
    {
        var url = await StartServerAsync();

        var client = await ConnectAsync(url);

        Assert.True(client.IsConnected);
        Assert.NotNull(client.ServerCapabilities);
        Assert.Equal("1.0", client.ServerCapabilities!.Version);
        Assert.Equal(ProtocolMode.DryRun, client.ServerCapabilities.Mode);
        Assert.Equal("CloudJump.Brain", client.ServerCapabilities.Client);
        Assert.Equal("0.1.0", client.ServerCapabilities.ClientVersion);
    }

    [Fact]
    public async Task EnvelopeEcho_TextFrameRoundTrip()
    {
        var url = await StartServerAsync();
        var client = await ConnectAsync(url);

        var envelope = MessageSerializer.Create(
            type: "test.echo",
            id: "test-123",
            session: "session-456",
            ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data: "hello-world");

        await client.SendEnvelopeAsync(envelope);

        var received = await TestTimeouts.WithTimeout(
            client.ReceiveAsync(), TestTimeout, "echo envelope not received");

        Assert.True(received.IsEnvelope);
        Assert.False(received.IsBinary);
        Assert.Equal("test.echo", received.Envelope!.Type);
        Assert.Equal("test-123", received.Envelope.Id);
        Assert.Equal("session-456", received.Envelope.Session);
        Assert.Equal("hello-world", received.Envelope.Data?.ToString());
    }

    [Fact]
    public async Task BinaryFramePush_PngBlobRoundTrip()
    {
        var url = await StartServerAsync();
        var client = await ConnectAsync(url);

        // Small PNG-ish blob: PNG magic bytes followed by pseudo-random body.
        var payload = new byte[64];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(payload, 0);
        new Random(42).NextBytes(payload.AsSpan(8));

        var header = BinaryFrameHeader.CreateVideo(
            seq: 42UL,
            timestamp: (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            width: 320,
            height: 240);

        await client.SendBinaryFrameAsync(header, payload);

        var received = await TestTimeouts.WithTimeout(
            client.ReceiveAsync(), TestTimeout, "binary frame echo not received");

        Assert.True(received.IsBinary);
        Assert.False(received.IsEnvelope);
        var echoedHeader = received.BinaryHeader ?? throw new InvalidOperationException("binary header missing");
        Assert.Equal(FrameKind.Video, echoedHeader.Kind);
        Assert.Equal(42UL, echoedHeader.Seq);
        Assert.Equal(header.Timestamp, echoedHeader.Timestamp);
        Assert.Equal(320, echoedHeader.Width);
        Assert.Equal(240, echoedHeader.Height);

        var echoedPayload = received.BinaryPayload.ToArray();
        Assert.Equal(payload.Length, echoedPayload.Length);
        Assert.Equal(payload, echoedPayload);
    }

    [Fact]
    public async Task DisconnectEvent_FiresWhenServerCloses()
    {
        var url = await StartServerAsync();
        var client = await ConnectAsync(url);

        Exception? disconnectEx = null;
        client.Disconnected += ex => Volatile.Write(ref disconnectEx, ex);

        // Kill the server; the client must observe the disconnect.
        var server = _server!;
        _server = null; // DisposeAsync must not dispose it twice
        await server.DisposeAsync();

        await TestTimeouts.WithTimeout(
            WaitForConditionAsync(() => Volatile.Read(ref disconnectEx) != null),
            TestTimeout,
            "disconnect event never fired");

        Assert.NotNull(Volatile.Read(ref disconnectEx));
    }

    [Fact]
    public async Task GracefulDisconnect_FiresDisconnectedWithNull()
    {
        var url = await StartServerAsync();
        var client = await ConnectAsync(url);

        Exception? disconnectEx = new InvalidOperationException("sentinel: event not fired yet");
        client.Disconnected += ex => Volatile.Write(ref disconnectEx, ex);

        await client.DisconnectAsync();
        Assert.False(client.IsConnected);

        await TestTimeouts.WithTimeout(
            WaitForConditionAsync(() => !(Volatile.Read(ref disconnectEx) is InvalidOperationException)),
            TestTimeout,
            "disconnect event never fired");

        // Client-initiated graceful close fires the event with null.
        Assert.Null(Volatile.Read(ref disconnectEx));
    }

    [Fact]
    public async Task SecondConnection_RejectedWithEnvelopeAndClose1008()
    {
        var url = await StartServerAsync();
        var first = await ConnectAsync(url);
        Assert.True(first.IsConnected);

        // A second client must be rejected: error envelope, then close 1008 (policy violation).
        var second = new BrainWebSocketClient(url: url); // MaxAttempts = 1
        var ex = await Assert.ThrowsAnyAsync<TransportHandshakeException>(
            () => second.ConnectAsync());
        Assert.Contains("Second session rejected", ex.Message);

        // The first session must be unaffected.
        var envelope = MessageSerializer.Create(
            type: "test.echo",
            id: "after-reject",
            session: "sess",
            ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data: "still-alive");
        await first.SendEnvelopeAsync(envelope);
        var received = await TestTimeouts.WithTimeout(
            first.ReceiveAsync(), TestTimeout, "first session echo not received");
        Assert.Equal("still-alive", received.Envelope!.Data?.ToString());

        await second.DisposeAsync();
    }

    [Fact]
    public void LoopbackBind_NonLoopbackHostsRefused()
    {
        Assert.Throws<ArgumentException>(() => new BrainWebSocketServer(port: 8767, host: "0.0.0.0"));
        Assert.Throws<ArgumentException>(() => new BrainWebSocketServer(port: 8767, host: "localhost"));
        Assert.Throws<ArgumentException>(() => new BrainWebSocketServer(port: 8767, host: "192.168.1.5"));
        Assert.Throws<ArgumentException>(() => new BrainWebSocketServer(port: 8767, host: "::1"));
        Assert.Throws<ArgumentException>(() => new BrainWebSocketServer(port: 8767, host: ""));
    }

    [Fact]
    public async Task LoopbackBind_127_0_0_1_AcceptsEphemeralPort()
    {
        var server = new BrainWebSocketServer(port: 0, host: "127.0.0.1");
        await server.StartAsync();
        try
        {
            Assert.True(server.Port > 0);
            Assert.True(server.IsRunning);

            var client = new BrainWebSocketClient(url: new Uri($"ws://127.0.0.1:{server.Port}/v1/session"));
            await TestTimeouts.WithTimeout(client.ConnectAsync(), TestTimeout, "connect timed out");
            Assert.NotNull(client.ServerCapabilities);
            await client.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectAsync_BackoffCappedAndAttemptsLimited()
    {
        // Nothing listens on this free port — every attempt must fail with connection-refused.
        var url = new Uri($"ws://127.0.0.1:{GetFreeTcpPort()}/v1/session");
        var log = new TestTransportLog();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new BrainWebSocketClient(
            url: url,
            log: log,
            reconnectOptions: new ReconnectOptions
            {
                MaxAttempts = 3,
                BaseDelay = TimeSpan.FromMilliseconds(10),
                MaxDelay = TimeSpan.FromMilliseconds(100),
                Jitter = 0
            }).ConnectAsync());

        Assert.Contains("after 3 attempts", ex.Message);

        // Exactly 3 connection attempts, and backoff waited between them (capped at 100 ms).
        Assert.Equal(3, log.CountContaining("Connecting to"));
        Assert.Equal(1, log.CountContaining("(attempt 1/"));
        Assert.Equal(1, log.CountContaining("(attempt 2/"));
        Assert.Equal(1, log.CountContaining("(attempt 3/"));
        Assert.Equal(2, log.CountContaining("Reconnect backoff: waiting"));
    }

    [Fact]
    public async Task ConnectAsync_HandshakeRejectionNotRetried()
    {
        var url = await StartServerAsync();
        var first = await ConnectAsync(url);

        var log = new TestTransportLog();
        var second = new BrainWebSocketClient(url: url, log: log, reconnectOptions: new ReconnectOptions
        {
            MaxAttempts = 5,
            BaseDelay = TimeSpan.FromMilliseconds(10)
        });

        // Even with 5 attempts allowed, an explicit server rejection throws immediately.
        await Assert.ThrowsAnyAsync<TransportHandshakeException>(
            () => second.ConnectAsync());
        Assert.Equal(1, log.CountContaining("Connecting to"));

        await second.DisposeAsync();
    }

    [Fact]
    public async Task SendReceive_AfterServerRestart_NewEndpointInstance()
    {
        // Client instances are single-session; after the server dies, a NEW client connects fine.
        var url = await StartServerAsync();
        var first = await ConnectAsync(url);

        var server = _server!;
        _server = null;
        await server.DisposeAsync();
        await first.DisposeAsync();
        _client = null;

        var url2 = await StartServerAsync();
        var second = await ConnectAsync(url2);

        var envelope = MessageSerializer.Create(
            type: "test.echo",
            id: "reconnect-1",
            session: "sess",
            ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data: "back-again");
        await second.SendEnvelopeAsync(envelope);
        var received = await TestTimeouts.WithTimeout(
            second.ReceiveAsync(), TestTimeout, "echo after restart not received");
        Assert.Equal("back-again", received.Envelope!.Data?.ToString());
    }

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(20);
        }
    }

    private static int GetFreeTcpPort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}

/// <summary>Small helper so no test can hang forever.</summary>
internal static class TestTimeouts
{
    public static async Task WithTimeout(Task task, TimeSpan timeout, string? message = null)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        if (completed != task) throw new TimeoutException(message ?? $"Timed out after {timeout.TotalSeconds:0.#}s");
        await task;
    }

    public static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout, string? message = null)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        if (completed != task) throw new TimeoutException(message ?? $"Timed out after {timeout.TotalSeconds:0.#}s");
        return await task;
    }
}
