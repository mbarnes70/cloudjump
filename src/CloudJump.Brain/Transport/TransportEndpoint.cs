using System;
using CloudJump.Protocol;

namespace CloudJump.Brain.Transport;

/// <summary>
/// A received transport message: either a JSON envelope or a binary media frame.
/// </summary>
public readonly record struct TransportMessage
{
    /// <summary>The JSON envelope if this is a text frame.</summary>
    public MessageEnvelope? Envelope { get; init; }

    /// <summary>The binary frame header if this is a binary frame.</summary>
    public BinaryFrameHeader? BinaryHeader { get; init; }

    /// <summary>The binary payload (slice of the received buffer). Valid only when <see cref="IsBinary"/> is true.</summary>
    public ReadOnlyMemory<byte> BinaryPayload { get; init; }

    /// <summary>True if this message is a binary frame.</summary>
    public bool IsBinary => BinaryHeader is not null;

    /// <summary>True if this message is a JSON envelope.</summary>
    public bool IsEnvelope => Envelope is not null;

    public static TransportMessage FromEnvelope(MessageEnvelope envelope)
        => new() { Envelope = envelope };

    public static TransportMessage FromBinary(BinaryFrameHeader header, ReadOnlyMemory<byte> payload)
        => new() { BinaryHeader = header, BinaryPayload = payload };
}

/// <summary>
/// Minimal transport endpoint abstraction so the PlannerLoop can run over WebSocket
/// without knowing WebSocket details.
/// </summary>
public interface ITransportEndpoint : IAsyncDisposable
{
    /// <summary>Whether the endpoint is currently connected and ready for I/O.</summary>
    bool IsConnected { get; }

    /// <summary>Send a JSON envelope.</summary>
    Task SendEnvelopeAsync(MessageEnvelope envelope, CancellationToken ct = default);

    /// <summary>Send a binary media frame (video/audio).</summary>
    Task SendBinaryFrameAsync(BinaryFrameHeader header, ReadOnlyMemory<byte> payload, CancellationToken ct = default);

    /// <summary>
    /// Receive the next message (envelope or binary frame). Completes when a full
    /// message is available or the connection closes.
    /// </summary>
    Task<TransportMessage> ReceiveAsync(CancellationToken ct = default);

    /// <summary>Fired when the connection is lost or gracefully closed.</summary>
    event Action<Exception?>? Disconnected;
}