/// <summary>
/// Handles WebSocket framing: text frames (JSON envelopes) and binary frames (media with BinaryFrame header).
/// </summary>
using CloudJump.Protocol;
using System.Text.Json;

namespace CloudJump.Brain.Transport;

public static class WebSocketFrame
{
    /// <summary>
    /// Serializes a MessageEnvelope to a JSON string for transmission as a text WebSocket frame.
    /// </summary>
    public static string SerializeEnvelope(MessageEnvelope envelope) =>
        MessageSerializer.Serialize(envelope);

    /// <summary>
    /// Deserializes a JSON string received from a text WebSocket frame into a MessageEnvelope.
    /// </summary>
    public static MessageEnvelope DeserializeEnvelope(string json) =>
        MessageSerializer.Deserialize(json);

    /// <summary>
    /// Maximum payload size for a binary frame (same as Protocol.MaxPayloadSize = 16 MB).
    /// </summary>
    public const int MaxPayloadSize = 16 * 1024 * 1024;

    /// <summary>
    /// Creates a binary WebSocket frame consisting of a BinaryFrameHeader (21 bytes, little-endian)
    /// followed by the payload bytes.
    /// </summary>
    public static byte[] CreateBinaryFrame(BinaryFrameHeader header, ReadOnlySpan<byte> payload)
    {
        var totalSize = BinaryFrameHeader.Size + payload.Length;
        if (totalSize > MaxPayloadSize + BinaryFrameHeader.Size)
            throw new ArgumentException($"Total frame size exceeds maximum payload size of {MaxPayloadSize} bytes.", nameof(payload));

        var buffer = new byte[totalSize];
        header.WriteTo(buffer);
        payload.CopyTo(buffer[BinaryFrameHeader.Size..]);
        return buffer;
    }

    /// <summary>
    /// Parses a binary WebSocket frame, extracting the BinaryFrameHeader and payload bytes.
    /// </summary>
    /// <exception cref="FormatException">Thrown when the frame is too small for the header.</exception>
    public static (BinaryFrameHeader header, byte[] payload) ParseBinaryFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < BinaryFrameHeader.Size)
            throw new FormatException($"Frame too small. Need at least {BinaryFrameHeader.Size} bytes for header.");

        var header = BinaryFrameHeader.ReadFrom(frame[..BinaryFrameHeader.Size]);
        var payload = frame[BinaryFrameHeader.Size..].ToArray();
        return (header, payload);
    }
}