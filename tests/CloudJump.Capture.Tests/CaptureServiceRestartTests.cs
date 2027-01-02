/// <summary>
/// CJ-P1-8 regression tests: capture must be ON-DEMAND and RESTARTABLE.
/// A stopped (or failed) capture session can be started again without
/// recreating the CaptureService — the old one-way "stopped" latch that made
/// Start() throw InvalidOperationException after Stop() is gone.
/// Also covers the new on-demand single-frame API (CaptureOnceAsync) and the
/// CJ-P1-9 dispose-race guard on CaptureService.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

public sealed class CaptureServiceRestartTests
{
    /// <summary>Policy that refuses EVERY frame — used to prove the policy gate
    /// is applied even on the on-demand single-frame path.</summary>
    private sealed class RejectAllPolicy : ICapturePolicy
    {
        public bool ShouldCapture(string processName) => false;
    }

    // ---------------------------------------------------------------------
    // Restartability (the latch is gone)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Restart_FramesFlowAgain_AfterStop()
    {
        // Real-screen regression: run #1 must produce frames; after Stop+Start
        // (run #2) frames must flow AGAIN. On headless/RDP sessions neither run
        // produces frames — then only the no-throw contract is verified.
        await using var svc = new CaptureService();

        svc.Start();
        var firstFrame = await TryReadFirstFrameAsync(svc, timeoutMs: 5000);
        svc.Stop();

        svc.Start(); // old code: InvalidOperationException — the latch
        var secondFrame = await TryReadFirstFrameAsync(svc, timeoutMs: 5000);
        svc.Stop();

        if (firstFrame is not null)
        {
            // A real screen exists: the restarted run must capture again.
            Assert.NotNull(secondFrame);
        }
    }

    [Fact]
    public async Task Stop_CompletesCurrentRun_Restart_ObservesFreshChannel()
    {
        // Per-run channels (CJ-P1-8): stopping completes ONLY the stopped run's
        // channel — its consumers finish instead of hanging — and a restart gets
        // a fresh, observable channel.
        await using var svc = new CaptureService();

        svc.Start();
        var oldRun = ReadAllWithTimeoutAsync(svc, timeoutMs: 10_000);
        await Task.Delay(150); // let the reader subscribe
        svc.Stop();

        var winner = await Task.WhenAny(oldRun, Task.Delay(10_000));
        Assert.Same(oldRun, winner); // the stopped run's enumeration COMPLETED (not hung)
        await oldRun; // no exception; drain any frames

        svc.Start(); // restart
        var newRun = ReadAllWithTimeoutAsync(svc, timeoutMs: 10_000);
        await Task.Delay(150);
        svc.Stop();

        winner = await Task.WhenAny(newRun, Task.Delay(10_000));
        Assert.Same(newRun, winner); // the restarted run also completes on Stop
        await newRun;
    }

    [Fact]
    public async Task Rapid_StartStopCycles_NoExceptions_BoundedQueue()
    {
        // 25 start/stop cycles: no exceptions, no dead loop, queue stays bounded.
        await using var svc = new CaptureService();
        for (var i = 0; i < 25; i++)
        {
            svc.Start();
            Assert.True(svc.QueuedFrameCount <= CaptureService.MaxQueuedFrames);
            svc.Stop();
        }
    }

    [Fact]
    public async Task Concurrent_StopAndDispose_NoObjectDisposedExceptionLeak_CJ_P1_9()
    {
        // CJ-P1-9 guard: Stop()/Dispose() racing the run loop's own CTS disposal
        // must not surface ObjectDisposedException. Start() after Dispose is
        // ALLOWED to throw ObjectDisposedException (documented contract) and is
        // tolerated here.
        var svc = new CaptureService();
        svc.Start();

        var tasks = new[]
        {
            Task.Run(() => { for (var i = 0; i < 50; i++) svc.Stop(); }),
            Task.Run(() => { for (var i = 0; i < 50; i++) svc.Stop(); }),
            Task.Run(() => svc.Dispose()),
        };

        await Task.WhenAll(tasks); // must not throw ObjectDisposedException
        svc.Dispose(); // idempotent second dispose
    }

    [Fact]
    public async Task Dispose_WhileLoopRunning_ChannelCompletes_NoDeadlock()
    {
        await using var svc = new CaptureService();
        svc.Start();
        await Task.Delay(150); // loop is running

        svc.Dispose();

        var read = ReadAllWithTimeoutAsync(svc, timeoutMs: 10_000);
        var winner = await Task.WhenAny(read, Task.Delay(10_000));
        Assert.Same(read, winner); // completes, does not hang
        await read;
    }

    // ---------------------------------------------------------------------
    // On-demand single-frame API
    // ---------------------------------------------------------------------

    [Fact]
    public async Task CaptureOnce_NeverThrows_ReturnsFrameOrNull()
    {
        await using var svc = new CaptureService();
        // Headless/RDP => null; real screen => a frame. Either way: no throw,
        // and it works WITHOUT any Start()/Stop() session (on-demand).
        var frame = await svc.CaptureOnceAsync();
        if (frame is not null)
        {
            Assert.NotEmpty(frame.Pixels);
            Assert.True(frame.JpegBytes.Length > 0 || frame.Pixels.Length > 0);
        }
    }

    [Fact]
    public async Task CaptureOnce_PolicyRefused_ReturnsNull()
    {
        // The exclusion policy is applied on the on-demand path too: a refused
        // frame is dropped before encode and surfaces as null.
        await using var svc = new CaptureService(policy: new RejectAllPolicy());
        var frame = await svc.CaptureOnceAsync();
        Assert.Null(frame);
    }

    [Fact]
    public async Task CaptureOnce_AfterDispose_ThrowsObjectDisposed()
    {
        var svc = new CaptureService();
        svc.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => svc.CaptureOnceAsync());
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static async Task<FrameData?> TryReadFirstFrameAsync(CaptureService svc, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await foreach (var frame in svc.GetFramesAsync().WithCancellation(cts.Token))
            {
                return frame;
            }
        }
        catch (OperationCanceledException)
        {
            // timeout or run stopped — no frame
        }
        return null;
    }

    private static async Task ReadAllWithTimeoutAsync(CaptureService svc, int timeoutMs)
    {
        // NOTE: the timeout exception is deliberately NOT swallowed — a hung
        // enumeration must fail the test (via the WhenAny check in the caller),
        // not complete silently. Inner timeout < outer WhenAny delay.
        using var cts = new CancellationTokenSource(timeoutMs);
        await foreach (var _ in svc.GetFramesAsync().WithCancellation(cts.Token))
        {
            // drain
        }
    }
}