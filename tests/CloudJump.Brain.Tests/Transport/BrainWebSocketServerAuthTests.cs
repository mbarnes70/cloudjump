using System;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain.Transport;
using Xunit;

namespace CloudJump.Brain.Tests.Transport;

/// <summary>
/// CJ-P2-17: the WebSocket server must reject (a) handshake requests carrying a
/// non-empty, non-loopback Origin header (any web page in the user's browser can
/// reach ws://127.0.0.1) and (b) connections without the per-launch token when one
/// is configured. NullTransportAuth stays the default so existing tests keep working.
/// </summary>
public sealed class BrainWebSocketServerAuthTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private static async Task<BrainWebSocketServer> StartAsync(string? token = null)
    {
        var server = new BrainWebSocketServer(port: 0, sharedToken: token);
        await server.StartAsync();
        return server;
    }

    private static async Task ConnectAsync(Uri url, Action<ClientWebSocketOptions>? configure = null)
    {
        using var ws = new ClientWebSocket();
        configure?.Invoke(ws.Options);
        await TestTimeouts.WithTimeout(ws.ConnectAsync(url, CancellationToken.None), TestTimeout, "connect timed out");
    }

    // ── Origin policy (unit, via InternalsVisibleTo) ──

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void OriginCheck_AllowsNativeClientsWithoutOrigin(string? origin)
        => Assert.False(BrainWebSocketServer.IsDisallowedOrigin(origin));

    [Theory]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://localhost:3000")]
    [InlineData("https://127.0.0.1")]
    public void OriginCheck_AllowsLoopbackOrigins(string origin)
        => Assert.False(BrainWebSocketServer.IsDisallowedOrigin(origin));

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("http://192.168.1.50:8080")]
    [InlineData("ftp://127.0.0.1")]
    [InlineData("not a uri")]
    public void OriginCheck_RejectsNonLoopbackAndMalformedOrigins(string origin)
        => Assert.True(BrainWebSocketServer.IsDisallowedOrigin(origin));

    // ── Origin policy (live handshake) ──

    [Fact]
    public async Task OriginCheck_NonLoopbackOrigin_HandshakeRejected()
    {
        var server = await StartAsync();
        try
        {
            var url = new Uri($"ws://127.0.0.1:{server.Port}/v1/session");
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(url, o =>
                o.SetRequestHeader("Origin", "https://evil.example.com")));
            Assert.IsAssignableFrom<WebSocketException>(ex);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ── Per-launch token gate ──

    [Fact]
    public async Task Token_MissingConnection_Rejected()
    {
        var server = await StartAsync(token: "launch-secret");
        try
        {
            var url = new Uri($"ws://127.0.0.1:{server.Port}/v1/session");
            await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(url));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Token_WrongConnection_Rejected()
    {
        var server = await StartAsync(token: "launch-secret");
        try
        {
            var url = new Uri($"ws://127.0.0.1:{server.Port}/v1/session");
            await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(url, o =>
                o.SetRequestHeader("X-CloudJump-Token", "wrong-token")));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Token_CorrectHeaderConnection_Accepted()
    {
        var server = await StartAsync(token: "launch-secret");
        try
        {
            var url = new Uri($"ws://127.0.0.1:{server.Port}/v1/session");
            await ConnectAsync(url, o => o.SetRequestHeader("X-CloudJump-Token", "launch-secret"));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Token_CorrectQueryParam_Accepted()
    {
        var server = await StartAsync(token: "launch-secret");
        try
        {
            var url = new Uri($"ws://127.0.0.1:{server.Port}/v1/session?token=launch-secret");
            await ConnectAsync(url);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Token_CorrectHeaderConnection_CanCompleteHandshake()
    {
        var server = await StartAsync(token: "launch-secret");
        try
        {
            var url = new Uri($"ws://127.0.0.1:{server.Port}/v1/session");
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("X-CloudJump-Token", "launch-secret");
            await TestTimeouts.WithTimeout(ws.ConnectAsync(url, CancellationToken.None), TestTimeout, "connect timed out");
            Assert.Equal(WebSocketState.Open, ws.State);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
