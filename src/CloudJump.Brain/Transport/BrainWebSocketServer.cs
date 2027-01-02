using System;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Protocol;

namespace CloudJump.Brain.Transport;

/// <summary>
/// Brain WebSocket server for Phase 1 (DESIGN.md §7).
/// Binds loopback ONLY (127.0.0.1) — the constructor throws for any other host.
/// Path /v1/session. Accepts exactly one session at a time; a second connection is
/// rejected with an `error` envelope followed by close 1008 (policy violation).
/// </summary>
public sealed class BrainWebSocketServer : IAsyncDisposable
{
    private const string SessionPath = "/v1/session";

    private int _port;
    private readonly string _host;
    private readonly ITransportLog _log;
    private readonly ITransportAuth _auth;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private HttpListener? _listener;
    private Task? _acceptLoop;
    private CancellationTokenSource? _cts;
    private WebSocket? _activeWebSocket;
    private volatile bool _disposed;

    /// <summary>The port the server is bound to (resolved immediately when constructed with 0).</summary>
    public int Port => _port;

    /// <summary>True while the listener is running.</summary>
    public bool IsRunning => _listener?.IsListening == true;

    /// <summary>Fired when the active client disconnects (gracefully or abnormally).</summary>
    public event Action<Exception?>? ClientDisconnected;

    /// <summary>
    /// Creates a server bound to loopback only.
    /// </summary>
    /// <param name="port">Port to bind; 0 picks a free loopback port immediately.</param>
    /// <param name="host">Must be exactly "127.0.0.1" — anything else throws.</param>
    /// <param name="log">Optional transport log.</param>
    /// <param name="auth">Optional auth seam (null = allow all; loopback-only is the Phase 1 boundary).</param>
    /// <param name="sharedToken">
    /// CJ-P2-17: per-launch shared token. When non-null, every connection must present
    /// it (as an <c>X-CloudJump-Token</c> header or a <c>token</c> query parameter) or the
    /// handshake is rejected with 401. Null keeps the legacy open behaviour so existing
    /// tests keep working — production callers SHOULD always pass a token.
    /// </param>
    /// <exception cref="ArgumentException">Thrown when host is not 127.0.0.1.</exception>
    public BrainWebSocketServer(
        int port = 8767,
        string host = "127.0.0.1",
        ITransportLog? log = null,
        ITransportAuth? auth = null,
        string? sharedToken = null)
    {
        if (!string.Equals(host, "127.0.0.1", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"BrainWebSocketServer binds loopback only: host must be 127.0.0.1, got '{host}'.", nameof(host));
        }

        _host = host;
        _log = log ?? NullTransportLog.Instance;
        _auth = auth ?? NullTransportAuth.Instance;
        _sharedToken = sharedToken;
        _port = port == 0 ? FindFreeLoopbackPort() : port;
    }

    /// <summary>CJ-P2-17: per-launch token, or null for the legacy open behaviour.</summary>
    private readonly string? _sharedToken;

    /// <summary>
    /// CJ-P2-17: a web page in the user's browser can open ws://127.0.0.1:PORT from
    /// any origin (the browser connects from loopback). Reject handshake requests
    /// carrying a non-empty Origin that is not a loopback host. An empty/absent
    /// Origin is allowed: native clients (ClientWebSocket) send no Origin.
    /// </summary>
    internal static bool IsDisallowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin)) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return true;
        if (uri.Scheme is not ("http" or "https")) return true;
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            return !IPAddress.IsLoopback(IPAddress.Parse(uri.Host));
        }
        catch (FormatException)
        {
            return true; // unparseable host — fail closed
        }
    }

    private static int FindFreeLoopbackPort()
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

    /// <summary>Starts the listener and the accept loop.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_listener != null) return Task.CompletedTask;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var linkedCt = _cts.Token;

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://{_host}:{_port}/");
        _log.Info($"Starting WebSocket server on http://{_host}:{_port}{SessionPath}");

        // Retry with a fresh free port if the prefix is taken (e.g. port probed-then-taken race).
        const int maxAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _listener.Start();
                break;
            }
            catch (HttpListenerException ex) when (attempt < maxAttempts && (ex.ErrorCode == 5 || ex.ErrorCode == 183))
            {
                _log.Warn($"Bind on port {_port} failed ({ex.Message}); retrying with a new port");
                _port = FindFreeLoopbackPort();
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://{_host}:{_port}/");
            }
        }

        _acceptLoop = Task.Run(() => AcceptLoopAsync(linkedCt), CancellationToken.None);
        _log.Info($"Server listening on port {_port}");
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener!.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ct.IsCancellationRequested &&
                    (ex is HttpListenerException || ex is ObjectDisposedException))
                {
                    break; // listener closed during shutdown
                }

                _ = Task.Run(() => HandleConnectionAsync(ctx, ct), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // expected on shutdown
        }
        catch (Exception ex)
        {
            _log.Error("Accept loop crashed", ex);
        }
    }

    private async Task HandleConnectionAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var remoteIp = ctx.Request.RemoteEndPoint?.Address?.ToString() ?? "unknown";
            var path = ctx.Request.Url?.AbsolutePath ?? "/";

            if (path != SessionPath)
            {
                _log.Warn($"Rejecting connection from {remoteIp}: wrong path '{path}'");
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            if (!IPAddress.IsLoopback(ctx.Request.RemoteEndPoint?.Address ?? IPAddress.None))
            {
                // Defense in depth: the listener already binds loopback only.
                _log.Warn($"Rejecting non-loopback remote {remoteIp}");
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                return;
            }

            if (!await _auth.AuthorizeAsync(remoteIp, path, ct).ConfigureAwait(false))
            {
                _log.Warn($"Auth rejected connection from {remoteIp}");
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                return;
            }

            // CJ-P2-17: reject cross-origin browser handshakes before anything else.
            if (IsDisallowedOrigin(ctx.Request.Headers["Origin"]))
            {
                _log.Warn($"Rejecting connection from {remoteIp}: non-loopback Origin '{ctx.Request.Headers["Origin"]}'");
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                return;
            }

            // CJ-P2-17: per-launch token gate. When a token is configured, a
            // connection without the correct token is rejected — a random web
            // page or local process cannot talk to the brain.
            if (_sharedToken is { Length: > 0 })
            {
                var presented = ctx.Request.Headers["X-CloudJump-Token"]
                    ?? ctx.Request.QueryString["token"];
                if (!string.Equals(presented, _sharedToken, StringComparison.Ordinal))
                {
                    _log.Warn($"Rejecting connection from {remoteIp}: missing or invalid token");
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Close();
                    return;
                }
            }

            // Exactly one session at a time (Phase 1).
            if (!_sessionGate.Wait(0))
            {
                _log.Warn($"Rejecting second connection from {remoteIp} (session busy)");
                await RejectSecondConnectionAsync(ctx, ct).ConfigureAwait(false);
                return;
            }

            _log.Info($"Accepting connection from {remoteIp}");
            WebSocket? ws = null;
            try
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(
                    subProtocol: null,
                    receiveBufferSize: 64 * 1024,
                    keepAliveInterval: TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                ws = wsCtx.WebSocket;
                Interlocked.Exchange(ref _activeWebSocket, ws);

                await HandleSessionAsync(ws, ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _activeWebSocket, null);
                _sessionGate.Release();
                _log.Info($"Connection from {remoteIp} ended");
                ClientDisconnected?.Invoke(null);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown
        }
        catch (Exception ex)
        {
            _log.Error("Connection handler error", ex);
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task RejectSecondConnectionAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
            var ws = wsCtx.WebSocket;

            var error = MessageSerializer.Create<string>(
                type: "error",
                id: Guid.NewGuid().ToString("N"),
                session: Guid.NewGuid().ToString("N"),
                ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                data: "Second session rejected: the brain accepts one session at a time");
            await WebSocketFrameIO.SendTextAsync(ws, MessageSerializer.Serialize(error), ct).ConfigureAwait(false);
            await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Second session rejected", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed to reject second connection: {ex.Message}");
        }
    }

    private async Task HandleSessionAsync(WebSocket ws, CancellationToken ct)
    {
        // Handshake: expect session.hello first.
        var helloBytes = await WebSocketFrameIO.ReadMessageAsync(ws, ct).ConfigureAwait(false);
        if (helloBytes is null)
        {
            _log.Warn("Client disconnected before handshake");
            return;
        }

        MessageEnvelope? helloEnv = null;
        try
        {
            helloEnv = MessageSerializer.Deserialize(System.Text.Encoding.UTF8.GetString(helloBytes));
        }
        catch (Exception ex)
        {
            _log.Warn($"Invalid hello envelope: {ex.Message}");
        }

        if (helloEnv?.Type != "session.hello")
        {
            await SendErrorAndCloseOutputAsync(ws, "Expected session.hello as first message", ct).ConfigureAwait(false);
            return;
        }

        var capsPayload = new SessionHelloPayload
        {
            Version = "1.0",
            Capabilities = ClientCapabilities.None,
            Mode = ProtocolMode.DryRun,
            Client = "CloudJump.Brain",
            ClientVersion = "0.1.0"
        };
        var capsEnvelope = MessageSerializer.Create(
            type: "session.capabilities",
            id: Guid.NewGuid().ToString("N"),
            session: helloEnv.Session,
            ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data: capsPayload);
        await WebSocketFrameIO.SendTextAsync(ws, MessageSerializer.Serialize(capsEnvelope), ct).ConfigureAwait(false);
        _log.Info("Handshake complete (session.capabilities sent)");

        // Message loop: echo every JSON envelope and every binary frame (Phase 1 brain echo).
        while (!ct.IsCancellationRequested)
        {
            var msgBytes = await WebSocketFrameIO.ReadMessageAsync(ws, ct).ConfigureAwait(false);
            if (msgBytes is null)
            {
                _log.Info("Client closed the connection");
                break;
            }

            MessageEnvelope? env = null;
            try
            {
                env = MessageSerializer.Deserialize(System.Text.Encoding.UTF8.GetString(msgBytes));
            }
            catch
            {
                env = null;
            }

            if (env is not null)
            {
                await WebSocketFrameIO.SendTextAsync(ws, MessageSerializer.Serialize(env), ct).ConfigureAwait(false);
            }
            else if (msgBytes.Length >= BinaryFrameHeader.Size)
            {
                var header = BinaryFrameHeader.ReadFrom(msgBytes);
                var payload = msgBytes.AsMemory(BinaryFrameHeader.Size);

                var outBuffer = new byte[BinaryFrameHeader.Size + payload.Length];
                header.WriteTo(outBuffer);
                payload.CopyTo(outBuffer.AsMemory(BinaryFrameHeader.Size));
                await WebSocketFrameIO.SendBinaryAsync(ws, outBuffer, ct).ConfigureAwait(false);
            }
            else
            {
                _log.Warn($"Dropping {msgBytes.Length}-byte message: not an envelope nor a binary frame");
            }
        }
    }

    private static async Task SendErrorAndCloseOutputAsync(WebSocket ws, string error, CancellationToken ct)
    {
        try
        {
            var envelope = MessageSerializer.Create<string>(
                type: "error",
                id: Guid.NewGuid().ToString("N"),
                session: Guid.NewGuid().ToString("N"),
                ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                data: error);
            await WebSocketFrameIO.SendTextAsync(ws, MessageSerializer.Serialize(envelope), ct).ConfigureAwait(false);
            await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, error, ct).ConfigureAwait(false);
        }
        catch
        {
            // best effort
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { }

        if (_activeWebSocket is { } ws)
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Server shutting down", timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch { }
        }

        try { _listener?.Close(); } catch { }
        try { _listener?.Abort(); } catch { }

        if (_acceptLoop is { } loop)
        {
            try { await loop.ConfigureAwait(false); } catch { }
        }

        try { _cts?.Dispose(); } catch { }
        try { _sessionGate.Dispose(); } catch { }
        _log.Info("Server disposed");
    }
}