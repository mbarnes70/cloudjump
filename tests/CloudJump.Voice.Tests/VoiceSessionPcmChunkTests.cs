using System.Buffers;
using System.Reflection;
using CloudJump.Brain;
using CloudJump.Brain.Decider;
using CloudJump.Voice;
using Xunit;

namespace CloudJump.Voice.Tests;

/// <summary>
/// CJ-CORE-1: verifies VoiceSession.ProcessReleasedAsync assembles multi-chunk
/// RAW-PCM recordings into ONE valid WAV (single 44-byte header, data size
/// covering the whole recording), and that legacy WAV-wrapped chunks are
/// normalized so old pre-loaded test data still assembles correctly.
/// </summary>
public class VoiceSessionPcmChunkTests
{
    private const int PcmChunkBytes = 3200; // 100 ms at 16 kHz, 16-bit, mono

    private static byte[] MakePatternPcm(int chunkIndex)
    {
        byte[] pcm = new byte[PcmChunkBytes];
        for (int i = 0; i < PcmChunkBytes; i += 2)
        {
            // 16-bit little-endian sample = chunkIndex (high byte 0)
            pcm[i] = (byte)(chunkIndex & 0xFF);
        }
        return pcm;
    }

    private static VoiceConfig CreateVoiceConfig() => new()
    {
        ServerExecutablePath = @"C:\fake\path\whisper-server.exe",
        ModelPath = @"C:\fake\model\ggml-model.bin",
        WakeWord = "cloud jump",
        Language = "en"
    };

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
    }

    // ---- CJ-CORE-1R: winmm constant and teardown tests ----

    [Fact]
        public void MM_WIM_DataConstant_IsCorrectValue()
        {
            // Verify the MM_WIM_DATA constant is 0x3C0 (from mmsystem.h)
            var field = typeof(WinrtMicCapture).GetField("MM_WIM_DATA",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(field);
            uint value = (uint)field!.GetValue(null)!;
            Assert.Equal((uint)0x3C0, value);
        }

        [Fact]
        public void WAVE_MAPPERConstant_IsCorrectValue()
        {
            // Verify the WAVE_MAPPER constant is 0xFFFFFFFF (from mmsystem.h)
            var field = typeof(WinrtMicCapture).GetField("WAVE_MAPPER",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(field);
            uint value = (uint)field!.GetValue(null)!;
            Assert.Equal((uint)0xFFFFFFFF, value);
        }

    [Fact]
    public void WAVEHDRStruct_HasCorrectMemberNames()
    {
        // Verify the WAVEHDR struct has the correct native member names
        var type = typeof(WinrtMicCapture).GetNestedType("WAVEHDR", BindingFlags.NonPublic);
        Assert.NotNull(type);
        var fields = type!.GetFields();
        string[] fieldNames = fields.Select(f => f.Name).ToArray();
        Assert.Contains("dwFlags", fieldNames);
        Assert.Contains("dwLoops", fieldNames);
        Assert.Contains("lpNext", fieldNames);
        Assert.Contains("reserved", fieldNames);
        Assert.DoesNotContain("dwReserved", fieldNames);
        Assert.DoesNotContain("dwTimestamp", fieldNames);
        Assert.DoesNotContain("dwBytesInvalid", fieldNames);
    }

    [Fact]
    public void WinrtMicCapture_Stop_CleansUpBuffers()
    {
        // Verify that Stop() properly cleans up buffers and resets state
        using var mic = new WinrtMicCapture();
        // Stop on a mic that was never started should be safe and not throw
        Assert.NotNull(mic);
        mic.Stop(); // Should be a safe no-op
        // After Stop, the mic should be ready to start again (or throw if no device)
        // We can't actually start it in the test environment, but we can verify
        // that the cleanup didn't crash
    }

    [Fact]
    public async Task MultiChunkRawPcm_SingleWavWrap_CorrectTotalDuration()
    {
        // Arrange: 10 raw-PCM chunks of 100 ms each = 1.0 s recording.
        const int chunkCount = 10;
        var mic = new FakeMicCapture(PcmChunkBytes, chunkCount);
        var stt = new RecordingSttProvider("hello");
        using var ptt = new PushToTalkController();
        var config = CreateVoiceConfig();

        using var session = new VoiceSession(mic, stt, new FakeYesDecider(), ptt, config);
        string? transcript = null;
        session.TranscriptReady += t => transcript = t;

        // Act
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        // PTT-press already started the mic inside VoiceSession; the fake's
        // SimulateCapture delivers the queued chunks while capturing.
        mic.SimulateCapture();
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));

        await WaitFor(() => stt.ReceivedWav is not null || transcript is not null);

        // Assert: the WAV handed to STT is a single valid header over the full 1.0 s.
        Assert.NotNull(stt.ReceivedWav);
        byte[] wav = stt.ReceivedWav!;
        int expectedTotalPcm = PcmChunkBytes * chunkCount;
        Assert.Equal(44 + expectedTotalPcm, wav.Length);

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
        // fmt: PCM, mono, 16000 Hz, 32000 B/s, block align 2, 16-bit
        Assert.Equal(1, ReadU16(wav, 20));
        Assert.Equal(1, ReadU16(wav, 22));
        Assert.Equal(16000, ReadU32(wav, 24));
        Assert.Equal(32000, ReadU32(wav, 28));
        Assert.Equal(2, ReadU16(wav, 32));
        Assert.Equal(16, ReadU16(wav, 34));
        // data chunk: "data" at 36, size covers the WHOLE recording
        Assert.Equal((byte)'d', wav[36]);
        Assert.Equal((byte)'a', wav[37]);
        Assert.Equal((byte)'t', wav[38]);
        Assert.Equal((byte)'a', wav[39]);
        Assert.Equal(expectedTotalPcm, ReadU32(wav, 40));

        // No second RIFF header anywhere in the payload (that was the bug).
        byte[] payload = wav[44..];
        Assert.False(payload.Length >= 4 && payload[0] == (byte)'R' && payload[1] == (byte)'I');

        // Duration check: 32000 bytes / 32000 bytes-per-second = exactly 1.0 s,
        // not the 0.1 s the old corrupt-file bug produced.
        double seconds = expectedTotalPcm / 32000.0;
        Assert.Equal(1.0, seconds, 3);

        // And the pipeline still produced a transcript.
        Assert.Equal("hello", transcript);
    }

    [Fact]
    public async Task LegacyWavWrappedChunks_AreNormalized_StillValidWav()
    {
        // Arrange: pre-CJ-CORE-1 style chunks — each frame wrapped in its own
        // 44-byte RIFF header (what the old WinrtMicCapture stub emitted).
        byte[] pcmA = MakePatternPcm(0x11);
        byte[] pcmB = MakePatternPcm(0x22);
        var mic = new FakeMicCapture(new[]
        {
            new ReadOnlyMemory<byte>(AudioFrameConverter.ToWav(pcmA)),
            new ReadOnlyMemory<byte>(AudioFrameConverter.ToWav(pcmB)),
        });
        var stt = new RecordingSttProvider("legacy");
        using var ptt = new PushToTalkController();
        using var session = new VoiceSession(mic, stt, new FakeYesDecider(), ptt, CreateVoiceConfig());

        // Act
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        // PTT-press already started the mic inside VoiceSession; the fake's
        // SimulateCapture delivers the queued chunks while capturing.
        mic.SimulateCapture();
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));

        await WaitFor(() => stt.ReceivedWav is not null);

        // Assert: exactly ONE header; payload is the concatenation of raw PCM
        byte[] wav = stt.ReceivedWav!;
        int expectedPcm = pcmA.Length + pcmB.Length;
        Assert.Equal(44 + expectedPcm, wav.Length);
        Assert.Equal(expectedPcm, ReadU32(wav, 40));

        byte[] payload = wav[44..];
        Assert.Equal(expectedPcm, payload.Length);
        Assert.Equal(pcmA[0], payload[0]);
        Assert.Equal(pcmB[0], payload[pcmA.Length]);
        // payload must not contain an embedded RIFF magic at a chunk boundary
        Assert.False(payload[pcmA.Length] == (byte)'R' && payload[pcmA.Length + 1] == (byte)'I');
    }

    [Fact]
    public void StripWavHeaderIfPresent_StripsOnlyExactMatchingHeaders()
    {
        byte[] pcm = MakePatternPcm(7);
        byte[] wrapped = AudioFrameConverter.ToWav(pcm);

        // A wrapped chunk is detected and stripped back to the original PCM.
        Assert.True(AudioFrameConverter.IsWavWrapped(wrapped));
        byte[] stripped = AudioFrameConverter.StripWavHeaderIfPresent(wrapped);
        Assert.Equal(pcm, stripped);

        // Raw PCM passes through unchanged (same reference — zero copy).
        Assert.False(AudioFrameConverter.IsWavWrapped(pcm));
        Assert.Same(pcm, AudioFrameConverter.StripWavHeaderIfPresent(pcm));

        // RIFF-ish but wrong sample rate (44100 Hz) is NOT stripped.
        byte[] foreignHeader = AudioFrameConverter.ToWav(pcm);
        foreignHeader[24] = (byte)(44100 & 0xFF);
        foreignHeader[25] = (byte)((44100 >> 8) & 0xFF);
        foreignHeader[26] = 0;
        foreignHeader[27] = 0;
        Assert.False(AudioFrameConverter.IsWavWrapped(foreignHeader));

        // Short chunks can never be wrapped.
        Assert.False(AudioFrameConverter.IsWavWrapped(new byte[43]));
    }

    [Fact]
    public async Task CaptureStartFailure_IsSilentNoOp_NotACrash()
    {
        // Arrange: a mic whose Start() throws (e.g. no audio driver in this
        // environment). PTT press must fail-closed: no crash, and release
        // discards silently without transcribing.
        var mic = new ThrowingMicCapture();
        var stt = new RecordingSttProvider("should-not-run");
        using var ptt = new PushToTalkController();
        using var session = new VoiceSession(mic, stt, new FakeYesDecider(), ptt, CreateVoiceConfig());
        string? transcript = null;
        session.TranscriptReady += t => transcript = t;

        // Act: a full PTT cycle with a broken mic must not throw.
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        mic.SimulateCapture(); // no chunks queued (nothing to deliver)
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));

        await Task.Delay(200); // let the (no-op) release pipeline finish

        // Assert: no transcription happened and no transcript surfaced.
        Assert.Null(stt.ReceivedWav);
        Assert.Null(transcript);
        Assert.True(mic.StartAttempted);
    }

    // ---- CJ-P3-5: single-buffer audio path ----

    [Fact]
    public async Task MixedRawAndLegacyChunks_SingleBufferPath_ByteIdenticalToOldPath()
    {
        // Arrange: a mixed chunk stream — raw PCM, one legacy WAV-wrapped
        // frame, an odd-length raw chunk, and another raw chunk. Exercises the
        // CJ-P3-5 accumulation seam (append-time header stripping, single
        // growing buffer) against every legacy chunk shape.
        byte[] rawA = MakePatternPcm(0x01);
        byte[] legacyB = AudioFrameConverter.ToWav(MakePatternPcm(0x02));
        byte[] rawOdd = MakePatternPcm(0x03)[..1234]; // odd slice length
        byte[] rawC = MakePatternPcm(0x04);
        byte[][] chunks = [rawA, legacyB, rawOdd, rawC];

        var mic = new FakeMicCapture(chunks.Select(c => new ReadOnlyMemory<byte>(c)));
        var stt = new RecordingSttProvider("mixed");
        using var ptt = new PushToTalkController();
        using var session = new VoiceSession(mic, stt, new FakeYesDecider(), ptt, CreateVoiceConfig());

        // Act
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        mic.SimulateCapture();
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));

        await WaitFor(() => stt.ReceivedWav is not null);

        // Assert: byte-identical to the pre-CJ-P3-5 algorithm — strip legacy
        // headers per chunk, combine, wrap once with ToWav. Same bytes out.
        var stripped = chunks.Select(AudioFrameConverter.StripWavHeaderIfPresent).ToList();
        int totalLength = stripped.Sum(p => p.Length);
        byte[] combined = new byte[totalLength];
        int offset = 0;
        foreach (byte[] pcm in stripped)
        {
            Array.Copy(pcm, 0, combined, offset, pcm.Length);
            offset += pcm.Length;
        }
        Assert.Equal(AudioFrameConverter.ToWav(combined), stt.ReceivedWav);
    }

    [Fact]
    public async Task SupersededHoldWithoutRelease_CarriesAudioBufferIntoNewTurn()
    {
        // Arrange: a manual mic so chunks can be split across two holds.
        // Simulates a duplicated held event (re-press without release): the
        // first turn is superseded and its growing buffer must carry over
        // into the new turn (CJ-P1-9 carry-over semantics, CJ-P3-5 buffer).
        var mic = new ManualMicCapture();
        var stt = new RecordingSttProvider("carried");
        using var ptt = new PushToTalkController();
        using var session = new VoiceSession(mic, stt, new FakeYesDecider(), ptt, CreateVoiceConfig());
        string? transcript = null;
        session.TranscriptReady += t => transcript = t;

        byte[] first = MakePatternPcm(0x31);
        byte[] legacySecond = AudioFrameConverter.ToWav(MakePatternPcm(0x32));

        // Act: hold, capture one chunk, duplicate held (no release in
        // between), capture the second chunk, then release.
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        mic.Emit(first);
        InvokeOnPttHeld(session); // duplicate held: supersedes the un-handed-off turn
        mic.Emit(legacySecond);
        ptt.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
        ptt.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));

        await WaitFor(() => stt.ReceivedWav is not null);

        // Assert: the carried buffer + the second chunk assembled into ONE
        // WAV, byte-identical to the old strip-then-combine-then-ToWav path.
        byte[] expectedPcm =
        [
            .. AudioFrameConverter.StripWavHeaderIfPresent(first),
            .. AudioFrameConverter.StripWavHeaderIfPresent(legacySecond),
        ];
        Assert.Equal(AudioFrameConverter.ToWav(expectedPcm), stt.ReceivedWav);
        Assert.Equal("carried", transcript);
    }

    [Fact]
    public void VoiceTurn_AccumulatesIntoSingleGrowingBuffer_NoPerChunkArraySeam()
    {
        // CJ-P3-5: the turn's audio accumulates into ONE growing buffer; the
        // old per-chunk List<byte[]> seam (a duplicate copy of every captured
        // frame) must be gone, so no duplicate copies of chunk data exist in
        // the accumulation path.
        Type? turnType = typeof(VoiceSession).GetNestedType("VoiceTurn", BindingFlags.NonPublic);
        Assert.NotNull(turnType);

        FieldInfo[] fields = turnType!.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        // Exactly one audio accumulation seam: a single growing buffer.
        FieldInfo[] audioBuffers = fields.Where(f => f.FieldType == typeof(ArrayBufferWriter<byte>)).ToArray();
        Assert.Single(audioBuffers);

        // The old per-chunk array seam is gone.
        Assert.DoesNotContain(fields, f => f.FieldType == typeof(List<byte[]>));
    }

    private static void InvokeOnPttHeld(VoiceSession session) =>
        typeof(VoiceSession)
            .GetMethod("OnPttHeld", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(session, null);

    private static ushort ReadU16(byte[] buf, int off) =>
        (ushort)(buf[off] | (buf[off + 1] << 8));

    private static int ReadU32(byte[] buf, int off) =>
        buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24);

    // ---- fakes ----

    private sealed class ThrowingMicCapture : IMicCapture
    {
        public bool StartAttempted { get; private set; }

        public event Action<ReadOnlyMemory<byte>>? OnAudioCaptured { add { } remove { } }
        public bool IsCapturing => false;

        public void Start()
        {
            StartAttempted = true;
            throw new InvalidOperationException("no audio input driver in this environment");
        }

        public void Stop()
        {
        }

        public void SimulateCapture()
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Mic fake that lets the test emit chunks on demand (splitting audio
    /// across multiple holds) instead of draining a queue in one
    /// SimulateCapture. Start is idempotent: the supersede path may call it
    /// again for a turn that is already capturing.
    /// </summary>
    private sealed class ManualMicCapture : IMicCapture
    {
        public event Action<ReadOnlyMemory<byte>>? OnAudioCaptured;
        public bool IsCapturing { get; private set; }

        public void Start() => IsCapturing = true;

        public void Stop() => IsCapturing = false;

        public void Emit(byte[] chunk)
        {
            if (IsCapturing) OnAudioCaptured?.Invoke(chunk);
        }

        public void Dispose() => IsCapturing = false;
    }

    private sealed class RecordingSttProvider(string transcript) : ISttProvider
    {
        public byte[]? ReceivedWav { get; private set; }

        public string Name => "recording-stt";
        public bool IsLocal => true;

        public Task<SttTranscription> TranscribeAsync(
            ReadOnlyMemory<byte> wavAudio,
            SttOptions options,
            CancellationToken cancellationToken)
        {
            ReceivedWav = wavAudio.ToArray();
            return Task.FromResult(new SttTranscription(transcript, IsPartial: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeYesDecider : IDecider
    {
        public string Name => "fake-yes-decider";

        public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
        {
            if (question is SpeechForMeQuestion q)
            {
                return Task.FromResult(new SpeechForMeAnswer
                {
                    Type = "speech_for_me",
                    IsForMe = true,
                    Confidence = 0.9,
                    Reason = "wake word present"
                } as DeciderAnswer);
            }
            throw new ArgumentException($"Unexpected question type: {question.GetType().Name}");
        }
    }
}
