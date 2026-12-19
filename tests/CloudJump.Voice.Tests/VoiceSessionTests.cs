using CloudJump.Brain;
using CloudJump.Brain.Decider;
using CloudJump.Voice;
using Xunit;

namespace CloudJump.Voice.Tests;

/// <summary>
/// Tests for VoiceSession: the push-to-talk → record → transcribe → decider loop.
/// Uses fakes only (FakeMicCapture, fake ISttProvider, fake IDecider); no real audio,
/// no network, no keys.
/// </summary>
public class VoiceSessionTests
{
    private static readonly byte[] SampleWavData = CreateSampleWav();
    private const string TestWakeWord = "cloud jump";

    /// <summary>
    /// Creates a minimal valid WAV file with silence for testing.
    /// </summary>
    private static byte[] CreateSampleWav()
    {
        // 16000 Hz, 16-bit, mono, 100ms of silence = 1600 bytes of PCM
        byte[] pcm = new byte[1600];
        int dataSize = pcm.Length;
        int fileSize = 12 + 24 + 8 + dataSize; // RIFF+fmt+data headers + data

        byte[] wav = new byte[fileSize];

        // RIFF header
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteUInt32LittleEndian(fileSize - 8, wav, 4);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';

        // fmt chunk
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        wav[16] = 0x18; wav[17] = 0x00; wav[18] = 0x00; wav[19] = 0x00;
        wav[20] = 0x01; // PCM
        wav[21] = 0x00;
        wav[22] = 0x01; wav[23] = 0x00; // mono
        WriteUInt32LittleEndian(16000, wav, 24); // sample rate
        WriteUInt32LittleEndian(32000, wav, 28); // byte rate
        wav[32] = 0x02; wav[33] = 0x00; // block align
        wav[34] = 0x10; wav[35] = 0x00; // bits per sample

        // data chunk
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteUInt32LittleEndian(dataSize, wav, 40);

        Array.Copy(pcm, 0, wav, 44, dataSize);
        return wav;
    }

    private static void WriteUInt32LittleEndian(int value, byte[] buffer, int offset)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    private static VoiceConfig CreateVoiceConfig() => new()
    {
        ServerExecutablePath = @"C:\fake\path\whisper-server.exe",
        ModelPath = @"C:\fake\model\ggml-model.bin",
        WakeWord = TestWakeWord,
        Language = "en"
    };

    private static ReadOnlyMemory<byte> WavAsReadOnly() => SampleWavData;

    [Fact]
    public async Task YesPath_EmittsTranscriptReady_EventFires()
    {
        // Arrange
        var mic = new FakeMicCapture(new[] { WavAsReadOnly() });
        var stt = new FakeSttProvider("hello cloud jump");
        var decider = new FakeDecider(true, "wake word detected");
        var ptt = new FakePushToTalkController();
        var config = CreateVoiceConfig();

        using var session = new VoiceSession(mic, stt, decider, ptt.Controller, config);
        TranscriptEvent? transcriptEvent = null;
        session.TranscriptReady += t => transcriptEvent = new TranscriptEvent(t);

        // Act
        ptt.PressCtrlAndSpace();
        mic.SimulateCapture();
        ptt.ReleaseKeys();

        // Wait for the async processing
        await Task.Delay(100);

        // Assert
        Assert.NotNull(transcriptEvent);
        Assert.Equal("hello cloud jump", transcriptEvent!.Transcript);
    }

    [Fact]
    public async Task NoPath_EmittsTranscriptDiscarded_EventFires()
    {
        // Arrange
        var mic = new FakeMicCapture(new[] { WavAsReadOnly() });
        var stt = new FakeSttProvider("just some words");
        var decider = new FakeDecider(false, "no wake word");
        var ptt = new FakePushToTalkController();
        var config = CreateVoiceConfig();

        using var session = new VoiceSession(mic, stt, decider, ptt.Controller, config);
        DiscardedEvent? discardedEvent = null;
        session.TranscriptDiscarded += r => discardedEvent = new DiscardedEvent(r);

        // Act
        ptt.PressCtrlAndSpace();
        mic.SimulateCapture();
        ptt.ReleaseKeys();

        await Task.Delay(100);

        // Assert
        Assert.NotNull(discardedEvent);
        Assert.Equal("no wake word", discardedEvent!.Reason);
    }

    [Fact]
    public async Task TranscribeFailure_DiscardsAndNoCrash()
    {
        // Arrange
        var mic = new FakeMicCapture(new[] { WavAsReadOnly() });
        var stt = new FakeSttProviderThrows();
        var decider = new FakeDecider(true, "won't be reached");
        var ptt = new FakePushToTalkController();
        var config = CreateVoiceConfig();

        using var session = new VoiceSession(mic, stt, decider, ptt.Controller, config);
        DiscardedEvent? discardedEvent = null;
        session.TranscriptDiscarded += r => discardedEvent = new DiscardedEvent(r);

        // Act
        ptt.PressCtrlAndSpace();
        mic.SimulateCapture();
        ptt.ReleaseKeys();

        await Task.Delay(100);

        // Assert
        Assert.NotNull(discardedEvent);
        Assert.Equal("transcribe-failure", discardedEvent!.Reason);
    }

    [Fact]
    public async Task DeciderTimeout_DiscardsFailClosed()
    {
        // Arrange
        var mic = new FakeMicCapture(new[] { WavAsReadOnly() });
        var stt = new FakeSttProvider("hello world");
        var decider = new FakeDeciderThrows();
        var ptt = new FakePushToTalkController();
        var config = CreateVoiceConfig();

        using var session = new VoiceSession(mic, stt, decider, ptt.Controller, config);
        DiscardedEvent? discardedEvent = null;
        session.TranscriptDiscarded += r => discardedEvent = new DiscardedEvent(r);

        // Act
        ptt.PressCtrlAndSpace();
        mic.SimulateCapture();
        ptt.ReleaseKeys();

        await Task.Delay(100);

        // Assert - fail-closed toward silence
        Assert.NotNull(discardedEvent);
        Assert.Equal("decider-timeout", discardedEvent!.Reason);
    }

    [Fact]
    public async Task PttWhileSilent_NoOpNoEvent()
    {
        // Arrange - hold then release without any capture
        var mic = new FakeMicCapture(Array.Empty<ReadOnlyMemory<byte>>());
        var stt = new FakeSttProvider("should not reach");
        var decider = new FakeDecider(true, "should not reach");
        var ptt = new FakePushToTalkController();
        var config = CreateVoiceConfig();

        using var session = new VoiceSession(mic, stt, decider, ptt.Controller, config);
        TranscriptEvent? transcriptEvent = null;
        DiscardedEvent? discardedEvent = null;
        session.TranscriptReady += t => transcriptEvent = new TranscriptEvent(t);
        session.TranscriptDiscarded += r => discardedEvent = new DiscardedEvent(r);

        // Act
        ptt.PressCtrlAndSpace();
        // Don't capture anything
        ptt.ReleaseKeys();

        await Task.Delay(100);

        // Assert - no events fired (per v0.50 constraint: PTT-while-silent no-op)
        Assert.Null(transcriptEvent);
        Assert.Null(discardedEvent);
    }

    // Helper types
    private class TranscriptEvent(string Transcript)
    {
        public string Transcript { get; } = Transcript;
    }

    private class DiscardedEvent(string Reason)
    {
        public string Reason { get; } = Reason;
    }

    private sealed class FakeSttProvider(string transcript) : ISttProvider
    {
        public string Name => "fake-stt";
        public bool IsLocal => true;

        public Task<SttTranscription> TranscribeAsync(
            ReadOnlyMemory<byte> wavAudio,
            SttOptions options,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new SttTranscription(transcript, IsPartial: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSttProviderThrows : ISttProvider
    {
        public string Name => "fake-stt";
        public bool IsLocal => true;

        public Task<SttTranscription> TranscribeAsync(
            ReadOnlyMemory<byte> wavAudio,
            SttOptions options,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Transcribe failed");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDecider(bool isForMe, string reason) : IDecider
    {
        public string Name => "fake-decider";

        public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
        {
            if (question is SpeechForMeQuestion q)
            {
                return Task.FromResult(new SpeechForMeAnswer
                {
                    Type = "speech_for_me",
                    IsForMe = isForMe,
                    Confidence = 0.9,
                    Reason = reason
                } as DeciderAnswer);
            }
            throw new ArgumentException($"Unexpected question type: {question.GetType().Name}");
        }
    }

    private sealed class FakeDeciderThrows : IDecider
    {
        public string Name => "fake-decider";

        public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
        {
            throw new OperationCanceledException();
        }
    }

    /// <summary>
    /// Helper to test PTT controller behavior without Win32 hooks.
    /// Uses the real PushToTalkController but injects keyboard events directly.
    /// </summary>
    private sealed class FakePushToTalkController
    {
        public PushToTalkController Controller { get; } = new();

        public void PressCtrlAndSpace()
        {
            // Ctrl down
            Controller.Observe(new KeyEvent(PushToTalkController.VkControl, true, Environment.TickCount64));
            // Space down
            Controller.Observe(new KeyEvent(PushToTalkController.VkSpace, true, Environment.TickCount64));
        }

        public void ReleaseKeys()
        {
            // Release space first
            Controller.Observe(new KeyEvent(PushToTalkController.VkSpace, false, Environment.TickCount64));
            // Then ctrl
            Controller.Observe(new KeyEvent(PushToTalkController.VkControl, false, Environment.TickCount64));
        }

        public void Dispose() => Controller.Dispose();
    }
}