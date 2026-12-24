// FB-9: Deterministic clean-exit shutdown sequence.
// Single authoritative implementation used by MainWindow.ShutdownAsync
// and by the tray exit path; extracted to a class for headless testability.
//
// Sequence (each step bounded where async):
//   1. Cancel + join background loops (with timeout)
//   2. Kill/await whisper-server child process (voice dispose, bounded)
//   3. Stop frame capture
//   4. Dispose composition/overlay
//   5. Dispose real session factory
//   6. Stop update check + dispose update service
//   7. Exit the process
namespace CloudJump.App;

/// <summary>
/// FB-9: Deterministic clean-exit shutdown sequence.
/// Idempotent: a second call to ExecuteAsync is a no-op.
/// </summary>
internal sealed class ShutdownSequence
{
    private readonly CancellationTokenSource? _cts;
    private readonly Task? _runningTask;
    private readonly Func<Task> _disposeVoice;
    private readonly Action _stopFrameProvider;
    private readonly Action _disposeCompositionAndOverlay;
    private readonly Action _disposeRealSessionFactory;
    private readonly Action _stopUpdateCheck;
    private readonly Action _exit;
    private readonly Action<string> _log;
    private readonly int _timeoutMs;
    private int _started;

    public ShutdownSequence(
        CancellationTokenSource? cts,
        Task? runningTask,
        Func<Task> disposeVoice,
        Action stopFrameProvider,
        Action disposeCompositionAndOverlay,
        Action disposeRealSessionFactory,
        Action stopUpdateCheck,
        Action exit,
        Action<string>? log = null,
        int timeoutMs = 5000)
    {
        _cts = cts;
        _runningTask = runningTask;
        _disposeVoice = disposeVoice;
        _stopFrameProvider = stopFrameProvider;
        _disposeCompositionAndOverlay = disposeCompositionAndOverlay;
        _disposeRealSessionFactory = disposeRealSessionFactory;
        _stopUpdateCheck = stopUpdateCheck;
        _exit = exit;
        _log = log ?? (_ => { });
        _timeoutMs = timeoutMs;
    }

    public int TimeoutMs => _timeoutMs;

    /// <summary>
    /// Runs the shutdown sequence exactly once (idempotent).
    /// </summary>
    public async Task ExecuteAsync()
    {
        // Idempotent guard: only the first caller runs the sequence.
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _log("[shutdown] clean shutdown sequence starting");

        // 1. Cancel background loops
        _cts?.Cancel();

        // 2. Wait for the running task with timeout
        if (_runningTask is not null)
        {
            var completed = await Task.WhenAny(
                _runningTask,
                Task.Delay(_timeoutMs)).ConfigureAwait(false);
            var joined = ReferenceEquals(completed, _runningTask);
            _log($"[shutdown] background task {(joined ? "joined" : "timed out after " + _timeoutMs + "ms")}");

            // Observe any exceptions from the running task so they can never
            // surface as an unobserved-task-exception crash:
            // - already faulted at join time: await observes it synchronously;
            // - still healthy (e.g. join timed out and it faults later): a
            //   fault-only continuation registered up front observes it.
            if (_runningTask.IsFaulted)
            {
                try { await _runningTask.ConfigureAwait(false); }
                catch (Exception ex) { _log("[shutdown] background task faulted: " + ex.Message); }
            }
            else
            {
                _ = _runningTask.ContinueWith(
                    t => _log("[shutdown] background task faulted: " +
                              t.Exception!.GetBaseException().Message),
                    TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        // 3. Kill/await whisper child process via voice disposal (bounded by timeout)
        try
        {
            var voiceTask = _disposeVoice();
            if (voiceTask.IsFaulted)
            {
                // Already faulted: await observes it synchronously.
                try { await voiceTask.ConfigureAwait(false); }
                catch (Exception ex) { _log("[shutdown] voice disposal failed: " + ex.Message); }
            }
            else
            {
                // Still healthy (e.g. join timed out and it faults later):
                // a fault-only continuation observes it so it can never go
                // unobserved.
                _ = voiceTask.ContinueWith(
                    t => _log("[shutdown] voice disposal faulted: " +
                              t.Exception!.GetBaseException().Message),
                    TaskContinuationOptions.OnlyOnFaulted);
            }
            await Task.WhenAny(voiceTask, Task.Delay(_timeoutMs)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log("[shutdown] voice disposal error: " + ex.Message);
        }

        // 4. Stop frame capture before composition disposal
        _stopFrameProvider();

        // 5. Dispose composition and overlay
        _disposeCompositionAndOverlay();

        // 6. Dispose real session factory
        _disposeRealSessionFactory();

        // 7. Stop update check + dispose update service
        _stopUpdateCheck();

        // 8. Exit the process
        _log("[shutdown] clean shutdown complete, exiting application");
        _exit();
    }
}
