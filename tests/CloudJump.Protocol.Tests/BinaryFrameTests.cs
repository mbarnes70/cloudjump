using CloudJump.Protocol;
using Xunit;

namespace CloudJump.Protocol.Tests;

public class BinaryFrameTests
{
    [Fact]
    public void VideoHeader_WriteRead_RoundTrip()
    {
        var header = BinaryFrameHeader.CreateVideo(
            seq: 42,
            timestamp: 1734456789000,
            width: 1920,
            height: 1080
        );
        
        var buffer = new byte[BinaryFrameHeader.Size];
        header.WriteTo(buffer);
        
        var readHeader = BinaryFrameHeader.ReadFrom(buffer);
        
        Assert.Equal(FrameKind.Video, readHeader.Kind);
        Assert.Equal(42UL, readHeader.Seq);
        Assert.Equal(1734456789000UL, readHeader.Timestamp);
        Assert.Equal((ushort)1920, readHeader.Width);
        Assert.Equal((ushort)1080, readHeader.Height);
    }
    
    [Fact]
    public void AudioHeader_WriteRead_RoundTrip()
    {
        var header = BinaryFrameHeader.CreateAudio(
            seq: 100,
            timestamp: 1734456789100,
            width: 0,
            height: 0
        );
        
        var buffer = new byte[BinaryFrameHeader.Size];
        header.WriteTo(buffer);
        
        var readHeader = BinaryFrameHeader.ReadFrom(buffer);
        
        Assert.Equal(FrameKind.Audio, readHeader.Kind);
        Assert.Equal(100UL, readHeader.Seq);
        Assert.Equal(1734456789100UL, readHeader.Timestamp);
        Assert.Equal((ushort)0, readHeader.Width);
        Assert.Equal((ushort)0, readHeader.Height);
    }
    
    [Fact]
    public void Header_ExactSize_21Bytes()
    {
        Assert.Equal(21, BinaryFrameHeader.Size);
    }
    
    [Fact]
    public void WriteFrame_HeaderAndPayload_Combined()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var payload = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }; // JPEG magic bytes
        
        var buffer = new byte[BinaryFrameHeader.Size + payload.Length];
        var written = BinaryFrame.WriteFrame(buffer, header, payload);
        
        Assert.Equal(BinaryFrameHeader.Size + payload.Length, written);
        
        var result = BinaryFrame.ReadFrame(buffer);
        
        Assert.Equal(FrameKind.Video, result.Header.Kind);
        Assert.Equal(1UL, result.Header.Seq);
        Assert.Equal(1000UL, result.Header.Timestamp);
        Assert.Equal((ushort)640, result.Header.Width);
        Assert.Equal((ushort)480, result.Header.Height);
        Assert.Equal(payload, result.Payload.ToArray());
    }
    
    [Fact]
    public void WriteFrame_PayloadTooLarge_Throws()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var payload = new byte[BinaryFrame.MaxPayloadSize + 1];
        var buffer = new byte[BinaryFrameHeader.Size + payload.Length];
        
        Assert.Throws<ArgumentException>(() => BinaryFrame.WriteFrame(buffer, header, payload));
    }
    
    [Fact]
    public void WriteFrame_BufferTooSmall_Throws()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var payload = new byte[100];
        var buffer = new byte[50]; // Too small
        
        Assert.Throws<ArgumentException>(() => BinaryFrame.WriteFrame(buffer, header, payload));
    }
    
    [Fact]
    public void ReadFrame_BufferTooSmall_Throws()
    {
        var buffer = new byte[10]; // Less than header size
        
        Assert.Throws<ArgumentException>(() => BinaryFrame.ReadFrame(buffer));
    }
    
    [Fact]
    public void ReadFrame_PayloadTooLarge_Throws()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var payload = new byte[BinaryFrame.MaxPayloadSize + 1];
        var buffer = new byte[BinaryFrameHeader.Size + payload.Length];
        
        BinaryFrame.WriteFrame(buffer, header, payload[..BinaryFrame.MaxPayloadSize]); // Write valid frame first
        
        // Now try to read with oversized payload (manually construct)
        var oversizedBuffer = new byte[BinaryFrameHeader.Size + BinaryFrame.MaxPayloadSize + 1];
        header.WriteTo(oversizedBuffer);
        
        Assert.Throws<ArgumentException>(() => BinaryFrame.ReadFrame(oversizedBuffer));
    }
    
    [Fact]
    public void TryReadFrom_ValidHeader_ReturnsTrue()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var buffer = new byte[BinaryFrameHeader.Size];
        header.WriteTo(buffer);
        
        var success = BinaryFrameHeader.TryReadFrom(buffer, out var readHeader, out var error);
        
        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(header.Kind, readHeader.Kind);
        Assert.Equal(header.Seq, readHeader.Seq);
    }
    
    [Fact]
    public void TryReadFrom_InvalidBuffer_ReturnsFalse()
    {
        var buffer = new byte[10];
        
        var success = BinaryFrameHeader.TryReadFrom(buffer, out var readHeader, out var error);
        
        Assert.False(success);
        Assert.NotNull(error);
    }
    
    [Fact]
    public void ReadFrom_UnknownKind_Throws()
    {
        // Start from a valid video header, then corrupt the kind byte to 0x03
        // (not video 0x01 nor audio 0x02).
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var buffer = new byte[BinaryFrameHeader.Size];
        header.WriteTo(buffer);
        buffer[0] = 0x03;
        
        // CR-V2 P2-3: unknown kind bytes fail closed instead of flowing into
        // the media pipeline as an out-of-range enum value.
        var ex = Assert.Throws<ArgumentException>(() => BinaryFrameHeader.ReadFrom(buffer));
        Assert.Contains("0x03", ex.Message);
    }
    
    [Fact]
    public void TryReadFrom_UnknownKind_ReturnsFalse()
    {
        var buffer = new byte[BinaryFrameHeader.Size];
        buffer[0] = 0x77; // arbitrary unknown kind byte
        
        var success = BinaryFrameHeader.TryReadFrom(buffer, out _, out var error);
        
        Assert.False(success);
        Assert.Contains("0x77", error);
    }
    
    [Fact]
    public void ReadFrom_ZeroKind_Throws()
    {
        var buffer = new byte[BinaryFrameHeader.Size]; // all zeros, kind 0x00
        
        Assert.Throws<ArgumentException>(() => BinaryFrameHeader.ReadFrom(buffer));
    }
    
    [Fact]
    public void TryReadFrame_ValidFrame_ReturnsTrue()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 640, 480);
        var payload = new byte[] { 1, 2, 3, 4 };
        var buffer = new byte[BinaryFrameHeader.Size + payload.Length];
        BinaryFrame.WriteFrame(buffer, header, payload);
        
        var success = BinaryFrame.TryReadFrame(buffer, out var readHeader, out var readPayload, out var error);
        
        Assert.True(success);
        Assert.Null(error);
        Assert.Equal(header.Kind, readHeader.Kind);
        Assert.Equal(payload, readPayload.ToArray());
    }
    
    [Fact]
    public void TryReadFrame_InvalidBuffer_ReturnsFalse()
    {
        var buffer = new byte[10];
        
        var success = BinaryFrame.TryReadFrame(buffer, out var readHeader, out var readPayload, out var error);
        
        Assert.False(success);
        Assert.NotNull(error);
    }
    
    [Fact]
    public void Header_LittleEndian_ByteOrder()
    {
        // Verify the exact byte layout for a known header
        var header = BinaryFrameHeader.CreateVideo(
            seq: 0x0102030405060708UL,
            timestamp: 0x1122334455667788UL,
            width: 0x1234,
            height: 0x5678
        );
        
        var buffer = new byte[BinaryFrameHeader.Size];
        header.WriteTo(buffer);
        
        // Kind = 1 (video)
        Assert.Equal(0x01, buffer[0]);
        
        // Seq (little-endian): 08 07 06 05 04 03 02 01
        Assert.Equal(0x08, buffer[1]);
        Assert.Equal(0x07, buffer[2]);
        Assert.Equal(0x06, buffer[3]);
        Assert.Equal(0x05, buffer[4]);
        Assert.Equal(0x04, buffer[5]);
        Assert.Equal(0x03, buffer[6]);
        Assert.Equal(0x02, buffer[7]);
        Assert.Equal(0x01, buffer[8]);
        
        // Timestamp (little-endian): 88 77 66 55 44 33 22 11
        Assert.Equal(0x88, buffer[9]);
        Assert.Equal(0x77, buffer[10]);
        Assert.Equal(0x66, buffer[11]);
        Assert.Equal(0x55, buffer[12]);
        Assert.Equal(0x44, buffer[13]);
        Assert.Equal(0x33, buffer[14]);
        Assert.Equal(0x22, buffer[15]);
        Assert.Equal(0x11, buffer[16]);
        
        // Width (little-endian): 34 12
        Assert.Equal(0x34, buffer[17]);
        Assert.Equal(0x12, buffer[18]);
        
        // Height (little-endian): 78 56
        Assert.Equal(0x78, buffer[19]);
        Assert.Equal(0x56, buffer[20]);
    }
    
    [Fact]
    public void MaxDimensions_FitInUInt16()
    {
        var header = BinaryFrameHeader.CreateVideo(1, 1000, 7680, 4320);
        var buffer = new byte[BinaryFrameHeader.Size];
        header.WriteTo(buffer);
        
        var readHeader = BinaryFrameHeader.ReadFrom(buffer);
        
        Assert.Equal((ushort)7680, readHeader.Width);
        Assert.Equal((ushort)4320, readHeader.Height);
    }
}
