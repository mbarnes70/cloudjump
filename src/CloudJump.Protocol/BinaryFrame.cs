using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace CloudJump.Protocol;

/// <summary>
/// Binary media frame header layout (21 bytes, little-endian):
/// 
/// Offset | Size | Field       | Description
/// -------|------|-------------|------------
/// 0      | 1    | kind        | FrameKind (0x01=video, 0x02=audio)
/// 1      | 8    | seq         | Sequence number (uint64)
/// 9      | 8    | timestamp   | Unix timestamp in milliseconds (uint64)
/// 17     | 2    | width       | Frame width in pixels (uint16)
/// 19     | 2    | height      | Frame height in pixels (uint16)
/// -------|------|-------------|------------
/// Total: 21 bytes
/// </summary>
public readonly record struct BinaryFrameHeader
{
    public const int Size = 21;
    
    public required FrameKind Kind { get; init; }
    public required ulong Seq { get; init; }
    public required ulong Timestamp { get; init; }
    public required ushort Width { get; init; }
    public required ushort Height { get; init; }
    
    /// <summary>
    /// Writes the header to a span.
    /// </summary>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < Size)
            throw new ArgumentException($"Destination span too small. Need {Size} bytes.", nameof(destination));
        
        destination[0] = (byte)Kind;
        BinaryPrimitives.WriteUInt64LittleEndian(destination[1..9], Seq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[9..17], Timestamp);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[17..19], Width);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[19..21], Height);
    }
    
    /// <summary>
    /// Reads the header from a span.
    /// </summary>
    public static BinaryFrameHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < Size)
            throw new ArgumentException($"Source span too small. Need {Size} bytes.", nameof(source));
        
        // CR-V2 P2-3: fail closed on unknown kind bytes. FrameKind is defined
        // as exactly 0x01 (video) / 0x02 (audio); an unchecked cast would let
        // a corrupted or newer-peer kind flow into the media pipeline as an
        // unknown enum value, where switch/kind == checks misroute it.
        var kind = source[0];
        if (kind != (byte)FrameKind.Video && kind != (byte)FrameKind.Audio)
            throw new ArgumentException($"Invalid frame kind: 0x{kind:X2}", nameof(source));
        
        return new BinaryFrameHeader
        {
            Kind = (FrameKind)kind,
            Seq = BinaryPrimitives.ReadUInt64LittleEndian(source[1..9]),
            Timestamp = BinaryPrimitives.ReadUInt64LittleEndian(source[9..17]),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(source[17..19]),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(source[19..21])
        };
    }
    
    /// <summary>
    /// Tries to read the header from a span.
    /// </summary>
    public static bool TryReadFrom(ReadOnlySpan<byte> source, out BinaryFrameHeader header, out string? error)
    {
        try
        {
            header = ReadFrom(source);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            header = default;
            error = ex.Message;
            return false;
        }
    }
    
    /// <summary>
    /// Creates a header for a video frame.
    /// </summary>
    public static BinaryFrameHeader CreateVideo(ulong seq, ulong timestamp, ushort width, ushort height)
    {
        return new BinaryFrameHeader
        {
            Kind = FrameKind.Video,
            Seq = seq,
            Timestamp = timestamp,
            Width = width,
            Height = height
        };
    }
    
    /// <summary>
    /// Creates a header for an audio frame.
    /// </summary>
    public static BinaryFrameHeader CreateAudio(ulong seq, ulong timestamp, ushort width, ushort height)
    {
        return new BinaryFrameHeader
        {
            Kind = FrameKind.Audio,
            Seq = seq,
            Timestamp = timestamp,
            Width = width,
            Height = height
        };
    }
}

/// <summary>
/// Helper for reading/writing binary frames (header + payload).
/// </summary>
public static class BinaryFrame
{
    /// <summary>
    /// Maximum frame payload size (16 MB).
    /// </summary>
    public const int MaxPayloadSize = 16 * 1024 * 1024;
    
    /// <summary>
    /// Writes a complete binary frame (header + payload) to a buffer.
    /// </summary>
    public static int WriteFrame(Span<byte> destination, BinaryFrameHeader header, ReadOnlySpan<byte> payload)
    {
        var totalSize = BinaryFrameHeader.Size + payload.Length;
        if (destination.Length < totalSize)
            throw new ArgumentException($"Destination too small. Need {totalSize} bytes.", nameof(destination));
        
        if (payload.Length > MaxPayloadSize)
            throw new ArgumentException($"Payload too large. Max {MaxPayloadSize} bytes.", nameof(payload));
        
        header.WriteTo(destination[..BinaryFrameHeader.Size]);
        payload.CopyTo(destination[BinaryFrameHeader.Size..]);
        return totalSize;
    }
    
    /// <summary>
    /// Reads a complete binary frame from a buffer.
    /// </summary>
    public static BinaryFrameResult ReadFrame(ReadOnlySpan<byte> source)
    {
        if (source.Length < BinaryFrameHeader.Size)
            throw new ArgumentException($"Source too small for frame header. Need at least {BinaryFrameHeader.Size} bytes.", nameof(source));
        
        var header = BinaryFrameHeader.ReadFrom(source[..BinaryFrameHeader.Size]);
        var payload = source[BinaryFrameHeader.Size..];
        
        if (payload.Length > MaxPayloadSize)
            throw new ArgumentException($"Payload too large: {payload.Length} bytes (max {MaxPayloadSize}).", nameof(source));
        
        return new BinaryFrameResult(header, payload);
    }
    
    /// <summary>
    /// Tries to read a complete binary frame from a buffer.
    /// </summary>
    public static bool TryReadFrame(ReadOnlySpan<byte> source, out BinaryFrameHeader header, out ReadOnlySpan<byte> payload, out string? error)
    {
        try
        {
            var result = ReadFrame(source);
            header = result.Header;
            payload = result.Payload;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            header = default;
            payload = default;
            error = ex.Message;
            return false;
        }
    }
}

/// <summary>
/// Result of reading a binary frame.
/// </summary>
public readonly ref struct BinaryFrameResult
{
    public BinaryFrameResult(BinaryFrameHeader header, ReadOnlySpan<byte> payload)
    {
        Header = header;
        Payload = payload;
    }
    
    public BinaryFrameHeader Header { get; }
    public ReadOnlySpan<byte> Payload { get; }
}
