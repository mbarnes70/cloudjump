using CloudJump.Brain.Decider;
using CloudJump.Voice;

namespace CloudJump.Voice;

/// <summary>
/// Records audio during push-to-talk, transcribes it, and asks the decider
/// whether the speech is "for me". Emits events with the transcript only when
/// the decider answers affirmatively.
/// </summary>
public class VoiceSession : IDisposable
{
    private readonly IMicCapture _micCapture;
    private readonly ISttProvider _sttProvider;
    private readonly IDecider _decider;
    private readonly PushToTalkController _pttController;
    private readonly VoiceConfig _config;
    private readonly object _gate = new();
    private bool _disposed;

    // Collect raw PCM chunks during capture (CJ-CORE-1: IMicCapture emits raw
    // 16 kHz/16-bit/mono PCM; VoiceSession wraps the whole recording once).
    private readonly List<byte[]> _capturedChunks = [];

    // Cancellation for current recording
    private CancellationTokenSource? _captureCts;

    /// <summary>
    /// Raised when the decider answers "yes" to SpeechForMeQuestion with the transcript.
    /// </summary>
    public event Action<string>? TranscriptReady;

    /// <summary>
    /// Raised when the transcript is discarded (decider says no, transcribe fails, or timeout).
    /// </summary>
    public event Action<string>? TranscriptDiscarded;

    /// <summary>
    /// Creates a voice session with the given components.
    /// </summary>
    /// <param name="micCapture">Microphone capture (real or fake).</param>
    /// <param name="sttProvider">Speech-to-text provider.</param>
    /// <param name="decider">The decider for "is this speech for me?" questions.</param>
    /// <param name="pttController">Push-to-talk controller state machine.</param>
    /// <param name="config">Voice configuration (language, wake word, etc.).</param>
    public VoiceSession(
        IMicCapture micCapture,
        ISttProvider sttProvider,
        IDecider decider,
        PushToTalkController pttController,
        VoiceConfig config)
    {
        _micCapture = micCapture ?? throw new ArgumentNullException(nameof(micCapture));
        _sttProvider = sttProvider ?? throw new ArgumentNullException(nameof(sttProvider));
        _decider = decider ?? throw new ArgumentNullException(nameof(decider));
        _pttController = pttController ?? throw new ArgumentNullException(nameof(pttController));
        _config = config ?? throw new ArgumentNullException(nameof(config));

        // Subscribe to PTT events
        _pttController.Held += OnPttHeld;
        _pttController.Released += OnPttReleased;

        // Subscribe to mic capture events
        _micCapture.OnAudioCaptured += OnAudioCaptured;
    }

    private void OnPttHeld()
    {
        lock (_gate)
        {
            if (_disposed) return;

            // Start capture. Fail-closed (P2-38 / v0.50): if the microphone
            // cannot start in this environment (no input device/driver, or an
            // OS-level capture fault), this turn simply produces no audio and
            // release is a silent no-op — never a crash.
            _captureCts = new CancellationTokenSource();
            _capturedChunks.Clear();
            try
            {
                _micCapture.Start();
            }
            catch
            {
                // Capture unavailable this turn; the pending release will find
                // no chunks and discard silently.
                _captureCts?.Dispose();
                _captureCts = null;
            }
        }
    }

    private void OnPttReleased()
    {
        _ = Task.Run(async () => await ProcessReleasedAsync());
    }

    private void OnAudioCaptured(ReadOnlyMemory<byte> chunk)
    {
        lock (_gate)
        {
            if (_disposed) return;

            // Accumulate the chunk as a copy of its array
            _capturedChunks.Add(chunk.ToArray());
        }
    }

    private async Task ProcessReleasedAsync()
    {
        // Acquire lock, get combined WAV, release lock
        byte[]? wavData = null;
        string? transcript = null;
        bool transcribeFailed = false;
        CancellationToken ct;

        lock (_gate)
        {
            if (_disposed) return;

            // Stop mic capture. P2-38: leave the turn token live for transcription + decider;
            // it is cancelled in the finally block when the turn completes.
            _micCapture.Stop();

            if (_capturedChunks.Count == 0)
            {
                // No audio captured, discard silently (PTT-while-silent no-op per v0.50 constraint).
                _captureCts?.Cancel(); _captureCts?.Dispose(); _captureCts = null;
                return;
            }

            // CJ-CORE-1: chunks are raw 16 kHz/16-bit/mono PCM. Normalize any
            // legacy WAV-wrapped chunk (pre-CJ-CORE-1 emitters put a 44-byte
            // header on every frame, which corrupted byte-for-byte
            // concatenation), then wrap the whole recording in exactly one
            // WAV header.
            var pcmChunks = new List<byte[]>(_capturedChunks.Count);
            int totalLength = 0;
            foreach (var chunk in _capturedChunks)
            {
                byte[] pcm = AudioFrameConverter.StripWavHeaderIfPresent(chunk);
                pcmChunks.Add(pcm);
                totalLength += pcm.Length;
            }

            if (totalLength == 0)
            {
                // Chunks carried no usable PCM: PTT-while-silent no-op
                // (v0.50 constraint) — discard without transcribing.
                _capturedChunks.Clear();
                _captureCts?.Cancel(); _captureCts?.Dispose(); _captureCts = null;
                return;
            }

            var combinedPcm = new byte[totalLength];
            int offset = 0;
            foreach (var pcm in pcmChunks)
            {
                Array.Copy(pcm, 0, combinedPcm, offset, pcm.Length);
                offset += pcm.Length;
            }

            wavData = AudioFrameConverter.ToWav(combinedPcm);
            _capturedChunks.Clear();
            ct = _captureCts?.Token ?? CancellationToken.None;
        }

        // Transcribe (outside lock - async)
        if (wavData != null)
        {
            try
            {
                var options = new SttOptions { Language = _config.Language };
                var result = await _sttProvider.TranscribeAsync(wavData, options, ct);
                transcript = result.Text;
            }
            catch (Exception)
            {
                transcribeFailed = true;
            }
        }

        if (transcribeFailed || string.IsNullOrEmpty(transcript))
        {
            TranscriptDiscarded?.Invoke("transcribe-failure");
            return;
        }

        // Ask decider if speech is for us (async)
        try
        {
            DeciderAnswer? answer = null;
            lock (_gate)
            {
                if (_disposed) return;
            }

            var question = new SpeechForMeQuestion(
                transcript,
                _config.WakeWord,
                _pttController.IsActive);
            answer = await _decider.AskAsync(question, ct);

            // Verify answer type matches
            if (answer is SpeechForMeAnswer speechAnswer &&
                speechAnswer.Type == "speech_for_me")
            {
                if (speechAnswer.IsForMe)
                {
                    TranscriptReady?.Invoke(transcript);
                }
                else
                {
                    TranscriptDiscarded?.Invoke(speechAnswer.Reason ?? "decider-reject");
                }
            }
            else
            {
                // Protocol violation or unexpected answer type - discard (fail-closed toward silence)
                TranscriptDiscarded?.Invoke("decider-timeout");
            }
        }
        catch (OperationCanceledException)
        {
            TranscriptDiscarded?.Invoke("decider-timeout");
        }
        catch (Exception)
        {
            TranscriptDiscarded?.Invoke("decider-timeout");
        }
        finally
        {
            // P2-38: cancel and clear the token that scoped the turn.
            lock (_gate) { _captureCts?.Cancel(); _captureCts?.Dispose(); _captureCts = null; }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            _pttController.Held -= OnPttHeld;
            _pttController.Released -= OnPttReleased;
            _micCapture.OnAudioCaptured -= OnAudioCaptured;

            _micCapture.Stop();
            _micCapture.Dispose();
            _captureCts?.Cancel();
            _captureCts?.Dispose();
            _captureCts = null;
        }

        GC.SuppressFinalize(this);
    }
}