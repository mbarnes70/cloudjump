using CloudJump.Brain.Decider;
using CloudJump.Voice;

namespace CloudJump.Voice;

/// <summary>
/// Records audio during push-to-talk, transcribes it, and asks the decider
/// whether the speech is "for me". Emits events with the transcript only when
/// the decider answers affirmatively.
/// </summary>
/// <remarks>
/// CJ-P1-9: every PTT press owns a <see cref="VoiceTurn"/> (its own
/// CancellationTokenSource + chunk list). The previous shared-field design let
/// a slow/previous turn's <c>finally</c> cancel and dispose the CTS belonging
/// to a NEWER turn (re-press during transcription), silently discarding the
/// newer utterance and misreporting the failure as "decider-timeout".
/// </remarks>
public class VoiceSession : IDisposable
{
    private readonly IMicCapture _micCapture;
    private readonly ISttProvider _sttProvider;
    private readonly IDecider _decider;
    private readonly PushToTalkController _pttController;
    private readonly VoiceConfig _config;
    private readonly object _gate = new();
    private bool _disposed;

    // CJ-P1-9: ONE turn object per PTT press — owns its cancellation source and
    // its raw PCM chunks. Replaces the old shared _captureCts/_capturedChunks
    // fields that raced across overlapping turns.
    private VoiceTurn? _currentTurn;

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

    /// <summary>
    /// CJ-P1-9: one PTT press = one VoiceTurn. Per-turn ownership of the CTS
    /// and chunk list removes the shared-field race where a slow release's
    /// finally could cancel/dispose the CTS of a newer turn.
    /// </summary>
    private sealed class VoiceTurn
    {
        public readonly CancellationTokenSource Cts = new();

        // Raw PCM chunks (CJ-CORE-1: IMicCapture emits raw 16 kHz/16-bit/mono
        // PCM; the turn wraps the whole recording once). Swapped (not cleared)
        // when the processing task steals them, so late drain audio can never
        // be read twice.
        public List<byte[]> Chunks = [];

        /// <summary>True once a release handed this turn to its processing task.</summary>
        public bool HandedOff;
    }

    /// <summary>
    /// CJ-P1-9 guard: cancel a turn CTS (and optionally dispose it) without
    /// racing other owners. ObjectDisposedException here means the
    /// cancellation/disposal already happened — safe to ignore.
    /// </summary>
    private static void CancelTurn(VoiceTurn turn, bool dispose)
    {
        try
        {
            turn.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed — cancellation was already effected.
        }

        if (dispose)
        {
            try
            {
                turn.Cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by a previous owner.
            }
        }
    }

    private void OnPttHeld()
    {
        lock (_gate)
        {
            if (_disposed) return;

            // CJ-P1-9: supersede handling for a previous turn that never saw
            // its release (re-press without release — e.g. a stuck or
            // duplicated held event).
            //  * A NEVER-handed-off turn is stale recording state: its audio
            //    is part of the same continuous utterance, so carry its
            //    pending chunks over to the new turn, then cancel+dispose its
            //    CTS (no processing task ever took ownership of it).
            //  * A HANDED-OFF turn owns its CTS and its processing task end
            //    to end: a new press does NOT cancel it. The utterance was
            //    released (complete); cancelling mid-transcription only loses
            //    a valid transcript and emits a spurious failure — which is
            //    exactly what the old shared-field design did on every
            //    re-press (CJ-P1-9).
            var superseded = _currentTurn;
            _currentTurn = new VoiceTurn();
            if (superseded != null && !superseded.HandedOff)
            {
                _currentTurn.Chunks.AddRange(superseded.Chunks);
                superseded.Chunks = [];
                CancelTurn(superseded, dispose: true);
            }

            // Start capture. Fail-closed (P2-38 / v0.50): if the microphone
            // cannot start in this environment (no input device/driver, or an
            // OS-level capture fault), this turn simply produces no audio and
            // release is a silent no-op — never a crash. The turn stays live
            // either way so the pending release always resolves cleanly.
            try
            {
                _micCapture.Start();
            }
            catch
            {
                // Capture unavailable this turn; the pending release will find
                // no chunks and discard silently.
            }
        }
    }

    private void OnPttReleased()
    {
        VoiceTurn? turn;
        lock (_gate)
        {
            if (_disposed) return;
            turn = _currentTurn;
            if (turn == null || turn.HandedOff)
            {
                return; // release without hold, or duplicate release — no-op
            }
            turn.HandedOff = true;

            // NOTE: _currentTurn intentionally keeps pointing at this turn.
            // The processing task stops the mic OUTSIDE this lock, and
            // WinrtMicCapture's stop-drain emits tail chunks through
            // OnAudioCaptured (CJ-P1-10 clipping fix) — they must still land
            // in THIS turn's list instead of being dropped.
        }
        _ = Task.Run(() => ProcessTurnAsync(turn));
    }

    private void OnAudioCaptured(ReadOnlyMemory<byte> chunk)
    {
        lock (_gate)
        {
            if (_disposed) return;

            // Accumulate the chunk as a copy of its array into the CURRENT
            // turn (CJ-P1-9: per-turn list, never a shared field).
            _currentTurn?.Chunks.Add(chunk.ToArray());
        }
    }

    private async Task ProcessTurnAsync(VoiceTurn turn)
    {
        try
        {
            // Acquire lock, get combined WAV, release lock
            byte[]? wavData = null;
            string? transcript = null;
            bool transcribeFailed = false;
            CancellationToken ct;

            // CJ-P1-10: stop the mic OUTSIDE the session lock. WinrtMicCapture's
            // stop path waits for in-flight OS capture callbacks to finish, and
            // those callbacks deliver into OnAudioCaptured, which takes _gate —
            // calling Stop() while holding _gate could deadlock the stop against
            // a callback. Stopping first also lets the drain's tail chunks land
            // in this turn's list before the steal below (CJ-P1-10 clipping fix:
            // the last ~buffer-duration of speech is no longer cut off).
            _micCapture.Stop();

            lock (_gate)
            {
                if (_disposed) return;

                // Steal this turn's chunks (swap in a fresh list so late audio
                // can never be read twice or leak into another turn's WAV).
                var chunks = turn.Chunks;
                turn.Chunks = [];

                if (chunks.Count == 0)
                {
                    // No audio captured, discard silently (PTT-while-silent no-op per v0.50 constraint).
                    return;
                }

                // CJ-CORE-1: chunks are raw 16 kHz/16-bit/mono PCM. Normalize any
                // legacy WAV-wrapped chunk (pre-CJ-CORE-1 emitters put a 44-byte
                // header on every frame, which corrupted byte-for-byte
                // concatenation), then wrap the whole recording in exactly one
                // WAV header.
                var pcmChunks = new List<byte[]>(chunks.Count);
                int totalLength = 0;
                foreach (var chunk in chunks)
                {
                    byte[] pcm = AudioFrameConverter.StripWavHeaderIfPresent(chunk);
                    pcmChunks.Add(pcm);
                    totalLength += pcm.Length;
                }

                if (totalLength == 0)
                {
                    // Chunks carried no usable PCM: PTT-while-silent no-op
                    // (v0.50 constraint) — discard without transcribing.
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

                // CJ-P2-38: leave the turn token live for transcription + decider;
                // it is cancelled in the finally block when the turn completes.
                // Read it INSIDE the lock: Dispose (which cancels/disposes the
                // current turn's CTS) also takes _gate, so the token cannot be
                // disposed mid-read here.
                ct = turn.Cts.Token;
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
                    TranscriptDiscarded?.Invoke("decider-unexpected-answer");
                }
            }
            catch (OperationCanceledException)
            {
                // The turn token was cancelled (e.g. session Dispose mid-turn).
                // Reason string kept as "decider-timeout" for backward
                // compatibility with the existing event-contract consumers.
                TranscriptDiscarded?.Invoke("decider-timeout");
            }
            catch (Exception)
            {
                // CJ-P1-9 review follow-up: previously EVERY failure in this
                // block was misreported as "decider-timeout"; a genuine decider
                // fault now has its own reason.
                TranscriptDiscarded?.Invoke("decider-error");
            }
        }
        finally
        {
            // CJ-P1-9: cancel and dispose THIS turn's CTS only. Per-turn
            // ownership means a later turn's CTS can never be cancelled or
            // disposed by this finally (the old shared-field bug). The
            // ObjectDisposedException guards inside CancelTurn cover overlaps
            // with supersede/Dispose, where cancellation already happened.
            CancelTurn(turn, dispose: true);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        VoiceTurn? turn;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            _pttController.Held -= OnPttHeld;
            _pttController.Released -= OnPttReleased;
            _micCapture.OnAudioCaptured -= OnAudioCaptured;

            turn = _currentTurn;
            _currentTurn = null;
        }

        // CJ-P1-10: Stop()/Dispose() the mic OUTSIDE the session lock — the
        // WinMM stop path waits for in-flight capture callbacks and must never
        // run while holding _gate (a concurrent OnAudioCaptured callback takes
        // _gate; stop-under-gate could deadlock against it).
        _micCapture.Stop();
        _micCapture.Dispose();

        // CJ-P1-9: cancel+dispose the turn captured at dispose time (recording
        // state). Turns already handed off own their CTS via their processing
        // task's finally; the ODE-guarded helper makes any overlap safe.
        if (turn != null)
        {
            CancelTurn(turn, dispose: true);
        }

        GC.SuppressFinalize(this);
    }
}