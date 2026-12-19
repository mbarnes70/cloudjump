/// <summary>
/// Lifecycle tests for the P0 memory fix: capture is ON-DEMAND (the ctor must
/// NOT auto-start the capture loop) and the frame backlog is bounded, so an
/// unconsumed or stalled CaptureService can never grow memory without limit.
/// Regression guard for the ~8 GB explosion (always-on loop -> unbounded
/// channel -> no consumer).
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

public sealed class CaptureServiceLifecycleTests
{
    [Fact]
    public async Task Constructor_DoesNotAutoStart_NoFramesWithoutStart()
    {
        await using var svc = new CaptureService();

        var gotFrame = false;
        var reader = Task.Run(async () =>
        {
            await foreach (var _ in svc.GetFramesAsync())
            {
                gotFrame = true;
                break;
            }
        });

        // The loop runs at ~10 fps when started; 700 ms is several cycles.
        var winner = await Task.WhenAny(reader, Task.Delay(700));
        Assert.NotSame(reader, winner); // timed out => no frame arrived
        Assert.False(gotFrame);
    }

    [Fact]
    public void Start_Stop_AreIdempotent()
    {
        var svc = new CaptureService();
        svc.Start();
        svc.Start(); // no-op: already running
        svc.Stop();
        svc.Stop(); // no-op: already stopped
        svc.Dispose();
    }

    [Fact]
    public void Start_AfterStop_Throws()
    {
        var svc = new CaptureService();
        svc.Start();
        svc.Stop();
        Assert.Throws<InvalidOperationException>(() => svc.Start());
        svc.Dispose();
    }

    [Fact]
    public async Task Backlog_IsBounded_EvenWithoutConsumer()
    {
        await using var svc = new CaptureService();
        svc.Start();

        // ~15 loop cycles at 10 fps with nobody reading.
        await Task.Delay(1500);

        Assert.True(
            svc.QueuedFrameCount <= CaptureService.MaxQueuedFrames,
            $"frame backlog {svc.QueuedFrameCount} exceeded cap {CaptureService.MaxQueuedFrames} " +
            "(P0 memory regression: unbounded accumulation)");

        svc.Stop();
    }
}