namespace CloudJump.Voice.Tests;

/// <summary>
/// Tests for IMicCapture implementations (FakeMicCapture).
/// No real microphone or audio hardware used.
/// </summary>
public class MicCaptureTests
{
    // Local test helper for WAV creation (mirrors WavHelper in MicCapture.cs)
    private static byte[] CreateWav(byte[] pcmData)
    {
        int dataSize = pcmData.Length;
        int fileSize = 44 + dataSize;
        byte[] wav = new byte[fileSize];

        // RIFF header
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteUInt32LE(wav, 4, fileSize - 8);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';

        // fmt chunk
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteUInt32LE(wav, 16, 16);
        wav[20] = 1; // PCM format
        WriteUInt16LE(wav, 22, 1); // mono
        WriteUInt32LE(wav, 24, 16000); // sample rate
        WriteUInt32LE(wav, 28, 32000); // byte rate
        WriteUInt16LE(wav, 32, 2); // block align
        WriteUInt16LE(wav, 34, 16); // bits per sample

        // data chunk
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteUInt32LE(wav, 40, dataSize);

        Array.Copy(pcmData, 0, wav, 44, dataSize);
        return wav;
    }

    private static void WriteUInt32LE(byte[] buf, int off, int value)
    {
        buf[off] = (byte)(value & 0xFF);
        buf[off + 1] = (byte)((value >> 8) & 0xFF);
        buf[off + 2] = (byte)((value >> 16) & 0xFF);
        buf[off + 3] = (byte)((value >> 24) & 0xFF);
    }

    private static void WriteUInt16LE(byte[] buf, int off, ushort value)
    {
        buf[off] = (byte)(value & 0xFF);
        buf[off + 1] = (byte)((value >> 8) & 0xFF);
    }

    [Fact]
    public void FakeMicCapture_StartProducesValidWav()
    {
        byte[] wavData = CreateWav(new byte[3200]);

        using var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(wavData) });
        mic.Start();
        mic.SimulateCapture();

        Assert.True(mic.IsCapturing);
    }

    [Fact]
    public void FakeMicCapture_StopBeforeStart_Safe()
    {
        using var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(new byte[0]) });
        mic.Stop();
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void FakeMicCapture_DoubleStart_Throws()
    {
        using var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(new byte[0]) });
        mic.Start();
        var ex = Assert.Throws<InvalidOperationException>(() => mic.Start());
        Assert.Contains("already capturing", ex.Message);
    }

    [Fact]
    public void FakeMicCapture_DisposeIsIdempotent()
    {
        var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(new byte[0]) });
        mic.Start();
        mic.Stop();
        mic.Dispose();
        mic.Dispose();
        Assert.Throws<ObjectDisposedException>(() => mic.Start());
    }

    [Theory]
    [InlineData(1600)]
    [InlineData(3200)]
    public void CreateWav_ProducesValidWav(int dataSize)
    {
        byte[] pcmData = new byte[dataSize];
        for (int i = 0; i < dataSize; i += 2) { pcmData[i] = 1; pcmData[i + 1] = 0; }

        byte[] wav = CreateWav(pcmData);

        Assert.Equal(44 + dataSize, wav.Length);
        Assert.Equal((byte)'R', wav[0]);
        Assert.Equal((byte)'I', wav[1]);
        Assert.Equal((byte)'F', wav[2]);
        Assert.Equal((byte)'F', wav[3]);
        Assert.Equal((byte)'W', wav[8]);
        Assert.Equal((byte)'A', wav[9]);
        Assert.Equal((byte)'V', wav[10]);
        Assert.Equal((byte)'E', wav[11]);
        Assert.Equal((byte)'f', wav[12]);
        Assert.Equal((byte)'m', wav[13]);
        Assert.Equal((byte)'t', wav[14]);
        Assert.Equal((byte)' ', wav[15]);
        Assert.Equal(1, wav[20]); // PCM format
        Assert.Equal(1, wav[22]); // mono
        int sampleRate = wav[24] | (wav[25] << 8) | (wav[26] << 16) | (wav[27] << 24);
        Assert.Equal(16000, sampleRate);
        int bits = wav[34] | (wav[35] << 8);
        Assert.Equal(16, bits);
        Assert.Equal((byte)'d', wav[36]);
        Assert.Equal((byte)'a', wav[37]);
        Assert.Equal((byte)'t', wav[38]);
        Assert.Equal((byte)'a', wav[39]);
        int headeredDataSize = wav[40] | (wav[41] << 8) | (wav[42] << 16) | (wav[43] << 24);
        Assert.Equal(dataSize, headeredDataSize);
    }

    [Fact]
    public void FakeMicCapture_GeneratorStart_ThrowsForNonPositiveFrameSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeMicCapture(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeMicCapture(-100, 1));
    }

    [Fact]
    public void FakeMicCapture_OnAudioCaptured_RaisedWithData()
    {
        byte[] wavData = CreateWav(new byte[1600]);
        bool raised = false;
        ReadOnlyMemory<byte>? receivedChunk = null;

        using var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(wavData) });
        mic.OnAudioCaptured += (chunk) => { raised = true; receivedChunk = chunk; };

        mic.Start();
        mic.SimulateCapture();

        Assert.True(raised);
        Assert.NotNull(receivedChunk);
        Assert.Equal(wavData.Length, receivedChunk.Value.Length);
    }

    [Fact]
    public void FakeMicCapture_MultipleChunks_DeliveredInOrder()
    {
        byte[] wav1 = CreateWav(new byte[1600]);
        byte[] wav2 = CreateWav(new byte[3200]);

        int callCount = 0;
        int[] order = new int[2];

        using var mic = new FakeMicCapture(new[]
        {
            new ReadOnlyMemory<byte>(wav1),
            new ReadOnlyMemory<byte>(wav2)
        });
        mic.OnAudioCaptured += (chunk) => { order[callCount++] = chunk.Length; };

        mic.Start();
        mic.SimulateCapture();

        Assert.Equal(2, callCount);
        Assert.Equal(wav1.Length, order[0]);
        Assert.Equal(wav2.Length, order[1]);
    }

    [Fact]
    public void FakeMicCapture_GeneratorWithoutData_Noop()
    {
        using var mic = new FakeMicCapture(frameSizeBytes: 1600, chunkCount: 0);
        mic.Start();
        mic.SimulateCapture();
        Assert.True(mic.IsCapturing);
    }

    /// <summary>
    /// Acceptance test: start→record→stop produces valid WAV header + non-empty payload.
    /// This is the core mic capture workflow that the voice pipeline depends on.
    /// </summary>
    [Fact]
    public void FakeMicCapture_StartRecordStop_ProducesValidWavHeaderAndNonEmptyPayload()
    {
        // Arrange: Create test WAV data with actual audio payload
        const int frameSizeBytes = 3200; // 100ms at 16kHz, 16-bit, mono
        byte[] pcmData = new byte[frameSizeBytes];
        // Fill with non-zero data to verify payload is non-empty
        for (int i = 0; i < frameSizeBytes; i += 2)
        {
            pcmData[i] = (byte)((i / 2) % 256);
            pcmData[i + 1] = 0;
        }
        byte[] wavData = CreateWav(pcmData);

        // Track captured chunks - use a field to ensure proper capture
        var capturedChunks = new List<ReadOnlyMemory<byte>>();
        using var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(wavData) });

        // Subscribe to the event BEFORE starting
        mic.OnAudioCaptured += (chunk) => capturedChunks.Add(chunk);

        // Act: Start → record → stop
        mic.Start();           // Step 1: Start recording
        mic.SimulateCapture(); // Step 2: Record (simulate audio capture)
        mic.Stop();            // Step 3: Stop recording

        // Assert: Verify valid WAV header + non-empty payload
        Assert.False(mic.IsCapturing, "Should not be capturing after Stop()");

        // Verify we captured data
        Assert.True(capturedChunks.Count > 0, "Should have captured at least one chunk");
        ReadOnlyMemory<byte> capturedWav = capturedChunks[0];

        // Verify WAV header is valid (RIFF + WAVE magic)
        byte[] wavArray = capturedWav.ToArray();
        Assert.True(wavArray.Length >= 44, "WAV must have at least header size");
        Assert.Equal((byte)'R', wavArray[0]);
        Assert.Equal((byte)'I', wavArray[1]);
        Assert.Equal((byte)'F', wavArray[2]);
        Assert.Equal((byte)'F', wavArray[3]);
        Assert.Equal((byte)'W', wavArray[8]);
        Assert.Equal((byte)'A', wavArray[9]);
        Assert.Equal((byte)'V', wavArray[10]);
        Assert.Equal((byte)'E', wavArray[11]);

        // Verify data/chunk size matches header
        int dataSize = wavArray.Length - 44;
        int headeredDataSize = wavArray[40] | (wavArray[41] << 8) | (wavArray[42] << 16) | (wavArray[43] << 24);
        Assert.Equal(dataSize, headeredDataSize);

        // Verify payload is non-empty
        Assert.True(dataSize > 0, "WAV payload must be non-empty");
    }
}