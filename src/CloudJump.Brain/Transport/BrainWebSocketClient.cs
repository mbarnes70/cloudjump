using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using CloudJump.Protocol;

namespace CloudJump.Brain.Transport;

/// <summary>
/// Options controlling connect retries with exponential backoff (capped).
/// </summary>
public sealed class ReconnectOptions
{
    /// <summary>Maximum connection attempts including the first. 1 = no retry.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Delay before the second attempt; grows exponentially afterwards.</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Upper bound for the exponential backoff delay.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Symmetric jitter factor (0..1) applied to each delay.</summary>
    public double Jitter { get; init; } = 0.1;
}

/// <summary>
/// Thrown when the server explicitly rejects the handshake (e.g. second session).
/// Not retried by <see cref="BrainWebSocketClient.ConnectAsync"/> — a rejection is deterministic.
/// </summary>
public sealed class TransportHandshakeException : Exception
{
    public TransportHandshakeException(string message) : base(message) { }
    public TransportHandshakeException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Brain WebSocket client for Phase 1 (DESIGN.md §7).
/// Connects to ws://127.0.0.1:8767/v1/session, performs the session.hello /
/// session.capabilities handshake, and exchanges JSON envelopes and binary frames.
/// Implements <see cref="ITransportEndpoint"/> so the future PlannerLoop can run over it
/// without knowing WebSocket details.
/// </summary>
public sealed class BrainWebSocketClient : ITransportEndpoint
{
    private readonly Uri _url;
    private readonly ClientCapabilities _capabilities;
    private readonly ProtocolMode _mode;
    private readonly ITransportLog _log;
    private readonly ITransportAuth _auth;
    private readonly ReconnectOptions _reconnectOptions;
    private readonly Channel<TransportMessage> _incoming = Channel.CreateUnbounded<TransportMessage>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private volatile bool _handshakeCompleted;
    private volatile bool _disposed;

    /// <summary>Server capabilities received in the session.capabilities handshake reply.</summary>
    public SessionHelloPayload? ServerCapabilities { get; private set; }

    /// <inheritdoc />
    public bool IsConnected => _ws?.State == WebSocketState.Open && _handshakeCompleted;

    /// <summary>Auth seam injected at construction (NullTransportAuth when none). Reserved for client-side auth.</summary>
    public ITransportAuth Auth => _auth;

    /// <summary>
    /// Fired when the connection ends. <c>null</c> means the client disconnected gracefully
    /// via <see cref="DisconnectAsync"/>; a non-null exception means the connection was lost
    /// or closed by the remote peer.
    /// </summary>
    public event Action<Exception?>? Disconnected;

    /// <summary>
    /// Creates a client. <paramref name="auth"/> is a reserved seam (Phase 1: loopback, no auth).
    /// </summary>
    public BrainWebSocketClient(
        Uri? url = null,
        ClientCapabilities capabilities = ClientCapabilities.CaptureFull | ClientCapabilities.Uia,
        ProtocolMode mode = ProtocolMode.DryRun,
        ITransportLog? log = null,
        ITransportAuth? auth = null,
        ReconnectOptions? reconnectOptions = null)
    {
        _url = url ?? new Uri("ws://127.0.0.1:8767/v1/session");
        _capabilities = capabilities;
        _mode = mode;
        _log = log ?? NullTransportLog.Instance;
        _auth = auth ?? NullTransportAuth.Instance;
        _reconnectOptions = reconnectOptions ?? new ReconnectOptions { MaxAttempts = 1 };
    }

    /// <summary>
    /// Connects, performs the hello/capabilities handshake, and starts the receive loop.
    /// Retries with capped exponential backoff up to <see cref="ReconnectOptions.MaxAttempts"/>.
    /// A <see cref="TransportHandshakeException"/> (explicit server rejection) is not retried.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsConnected) return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var linkedCt = _cts.Token;

        var attempt = 0;
        var delay = _reconnectOptions.BaseDelay;
        while (true)
        {
            attempt++;
            try
            {
                _log.Info($"Connecting to {_url} (attempt {attempt}/{_reconnectOptions.MaxAttempts})");
                await ConnectOnceAsync(linkedCt).ConfigureAwait(false);
                _log.Info("Connected; handshake complete");
                return;
            }
            catch (TransportHandshakeException)
            {
                throw; // deterministic rejection — retrying cannot help
            }
            catch (OperationCanceledException) when (linkedCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"Connection attempt {attempt}/{_reconnectOptions.MaxAttempts} failed: {ex.Message}");
                if (attempt >= _reconnectOptions.MaxAttempts)
                {
                    throw new InvalidOperationException(
                        $"Failed to connect to {_url} after {attempt} attempts", ex);
                }
            }

            // Capped exponential backoff with symmetric jitter.
            var jitter = 1.0 + (_reconnectOptions.Jitter == 0
                ? 0
                : (Random.Shared.NextDouble() * 2 - 1) * _reconnectOptions.Jitter);
            var wait = TimeSpan.FromMilliseconds(
                Math.Max(1, Math.Min(delay.TotalMilliseconds * jitter, _reconnectOptions.MaxDelay.TotalMilliseconds)));
            _log.Info($"Reconnect backoff: waiting {wait.TotalMilliseconds:F0} ms before attempt {attempt + 1}");
            try
            {
                await Task.Delay(wait, linkedCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedCt.IsCancellationRequested)
            {
                throw new OperationCanceledException("Connect cancelled during backoff", linkedCt);
            }
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, _reconnectOptions.MaxDelay.TotalMilliseconds));
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30); // protocol-level ping/pong keepalive

        await ws.ConnectAsync(_url, ct).ConfigureAwait(false);
        _ws = ws;

        // session.hello
        var hello = new SessionHelloPayload
        {
            Version = "1.0",
            Capabilities = _capabilities,
            Mode = _mode,
            Client = "CloudJump.App",
            ClientVersion = "0.1.0"
        };
        var helloEnvelope = MessageSerializer.Create(
            type: "session.hello",
            id: Guid.NewGuid().ToString("N"),
            session: Guid.NewGuid().ToString("N"),
            ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            data: hello);
        await WebSocketFrameIO.SendTextAsync(ws, MessageSerializer.Serialize(helloEnvelope), ct).ConfigureAwait(false);

        // session.capabilities (or error on rejection)
        var replyBytes = await WebSocketFrameIO.ReadMessageAsync(ws, ct).ConfigureAwait(false);
        if (replyBytes is null)
        {
            throw new TransportHandshakeException("Server closed the connection during handshake");
        }

        MessageEnvelope reply;
        try
        {
            reply = MessageSerializer.Deserialize(System.Text.Encoding.UTF8.GetString(replyBytes));
        }
        catch (Exception ex)
        {
            throw new TransportHandshakeException("Handshake reply was not a valid envelope", ex);
        }

        if (reply.Type == "error")
        {
            throw new TransportHandshakeException($"Server rejected handshake: {reply.Data}");
        }
        if (reply.Type != "session.capabilities")
        {
            throw new TransportHandshakeException($"Expected session.capabilities, got '{reply.Type}'");
        }

        ServerCapabilities = MessageSerializer.Deserialize<SessionHelloPayload>(System.Text.Encoding.UTF8.GetString(replyBytes)).Data;
        _handshakeCompleted = true;

        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_ws, ct), CancellationToken.None);
    }

    private async Task ReceiveLoopAsync(WebSocket ws, CancellationToken ct)
    {
        Exception? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msgBytes = await WebSocketFrameIO.ReadMessageAsync(ws, ct).ConfigureAwait(false);
                if (msgBytes is null)
                {
                    _log.Info("Connection closed by remote peer");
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
                    await _incoming.Writer.WriteAsync(TransportMessage.FromEnvelope(env), ct).ConfigureAwait(false);
                }
                else if (msgBytes.Length >= BinaryFrameHeader.Size)
                {
                    var header = BinaryFrameHeader.ReadFrom(msgBytes);
                    await _incoming.Writer.WriteAsync(
                        TransportMessage.FromBinary(header, msgBytes.AsMemory(BinaryFrameHeader.Size)), ct).ConfigureAwait(false);
                }
                else
                {
                    _log.Warn($"Dropping {msgBytes.Length}-byte message: not an envelope nor a binary frame");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // graceful local shutdown
        }
        catch (Exception ex)
        {
            _log.Error("Receive loop failed", ex);
            error = ex;
        }
        finally
        {
            _handshakeCompleted = false;
            _incoming.Writer.TryComplete(error);
            Disconnected?.Invoke(error ?? (ct.IsCancellationRequested ? null : new InvalidOperationException("Connection closed by remote peer")));
        }
    }

    /// <inheritdoc />
    public async Task SendEnvelopeAsync(MessageEnvelope envelope, CancellationToken ct = default)
    {
        var ws = _ws ?? throw new InvalidOperationException("Not connected");
        if (ws.State != WebSocketState.Open) throw new InvalidOperationException("Not connected");

        var json = MessageSerializer.Serialize(envelope);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WebSocketFrameIO.SendTextAsync(ws, json, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SendBinaryFrameAsync(BinaryFrameHeader header, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var ws = _ws ?? throw new InvalidOperationException("Not connected");
        if (ws.State != WebSocketState.Open) throw new InvalidOperationException("Not connected");

        var buffer = new byte[BinaryFrameHeader.Size + payload.Length];
        header.WriteTo(buffer);
        payload.CopyTo(buffer.AsMemory(BinaryFrameHeader.Size));

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WebSocketFrameIO.SendBinaryAsync(ws, buffer, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<TransportMessage> ReceiveAsync(CancellationToken ct = default)
    {
        try
        {
            return await _incoming.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new InvalidOperationException("Connection closed", ex);
        }
    }

    /// <summary>
    /// Gracefully disconnects: sends a close frame (with timeout), cancels the receive loop, disposes.
    /// Fires <see cref="Disconnected"/> with null.
    /// </summary>
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        if (_cts is { } cts)
        {
            try { cts.Cancel(); } catch { }
        }

        if (_ws is { State: WebSocketState.Open or WebSocketState.CloseReceived } ws)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn($"Graceful close did not complete cleanly: {ex.Message}");
            }
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { }

        if (_receiveLoop is { } loop)
        {
            try { await loop.ConfigureAwait(false); } catch { }
        }

        if (_ws is { } ws)
        {
            try { ws.Abort(); } catch { }
            try { ws.Dispose(); } catch { }
        }

        try { _cts?.Dispose(); } catch { }
        try { _sendLock.Dispose(); } catch { }
        _incoming.Writer.TryComplete();
        _log.Info("Client disposed");
    }
}