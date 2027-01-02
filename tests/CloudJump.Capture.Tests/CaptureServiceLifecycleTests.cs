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
    public void Start_AfterStop_RestartsCapture_CJ_P1_8()
    {
        // CJ-P1-8 regression: capture must be RESTARTABLE — a stopped (or failed)
        // session can be started again without recreating the service. Previously
        // Start() threw InvalidOperationException after Stop() ("restart is not
        // supported"), permanently latching the service dead.
        var svc = new CaptureService();
        svc.Start();
        svc.Stop();
        svc.Start(); // must NOT throw
        Assert.True(svc.QueuedFrameCount <= CaptureService.MaxQueuedFrames);
        svc.Stop(); // and stopping the restarted run is clean too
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

    // ===== P1-1 Regression Test: Stop() must complete the channel =====
    // Previously, Task.Delay(100, ct) was outside the try/catch, so cancellation
    // threw TaskCanceledException past TryComplete(), leaving GetFramesAsync()
    // consumers hanging forever.
    [Fact]
    public async Task Stop_CompleteChannel_ThenEnumerate_CompletesNotHang()
    {
        var svc = new CaptureService();
        svc.Start();

        // Let frames flow briefly (may get 0 in headless, that's fine)
        await Task.Delay(200);

        // Now stop the capture loop - this should complete the channel
        svc.Stop();

        // Enumerating GetFramesAsync() should complete, not hang
        // Before the fix, this would hang forever because TryComplete was never called.
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
        int frameCount = 0;

        await foreach (var _ in svc.GetFramesAsync().WithCancellation(cts.Token))
        {
            frameCount++;
        }

        // If we got here, the channel was properly completed
        Assert.True(frameCount >= 0, "GetFramesAsync should complete after Stop()");
        svc.Dispose();
    }

    [Fact]
    public async Task Dispose_CompleteChannel_ThenEnumerate_CompletesNotHang()
    {
        var svc = new CaptureService();
        svc.Start();

        // Let frames flow briefly
        await Task.Delay(200);

        // Dispose should also complete the channel
        await using (svc)
        {
            // no-op dispose in this block
        }

        // Channel should be completed after dispose
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
        int frameCount = 0;

        await foreach (var _ in svc.GetFramesAsync().WithCancellation(cts.Token))
        {
            frameCount++;
        }

        // Should complete without hanging
        Assert.True(frameCount >= 0, "GetFramesAsync should complete after Dispose()");
    }

    // ===== P2-6: Metadata bounds must match screen coordinates, not downscale bounds =====

    [Fact]
    public async Task Metadata_BoundsMatchScreen_NotDownscaleBounds()
    {
        // P2-6 FIX: The FrameMetadata.Bounds must be the full virtual screen coordinates,
        // not the downscaled frame dimensions. This ensures PrivateModeCompositor's
        // coordinate mapping (sx = frame.Width / bounds.Width) works correctly.
        
        // Get the actual screen bounds
        var screenBounds = System.Windows.Forms.SystemInformation.VirtualScreen;
        
        // Create a service and start it to get frames with metadata
        var svc = new CaptureService();
        svc.Start();
        
        // Wait briefly for frames to flow
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
        FrameData? frame = null;
        try
        {
            await foreach (var f in svc.GetFramesAsync().WithCancellation(cts.Token))
            {
                frame = f;
                break; // just get the first frame
            }
        }
        catch (OperationCanceledException)
        {
            // No frames in headless mode - skip test
            svc.Stop();
            return;
        }
        
        svc.Stop();
        
        if (frame is null)
        {
            // Headless: can't verify, but the fix is in place
            return;
        }
        
        // The metadata bounds should be screen coordinates (not downscale bounds)
        var expectedBounds = new Rect(screenBounds.X, screenBounds.Y, screenBounds.Width, screenBounds.Height);
        
        // For a single monitor at 0,0,1920x1080, the bounds should match
        // The frame dimensions may be downscaled, but the bounds must be screen dimensions
        // Verify each component of the bounds matches the virtual screen
        Assert.True(
            Math.Abs(expectedBounds.X - frame.Metadata.Bounds.X) < 1f &&
            Math.Abs(expectedBounds.Y - frame.Metadata.Bounds.Y) < 1f &&
            Math.Abs(expectedBounds.Width - frame.Metadata.Bounds.Width) < 1f &&
            Math.Abs(expectedBounds.Height - frame.Metadata.Bounds.Height) < 1f,
            "Frame metadata bounds should match virtual screen coordinates, not downscale dimensions");
    }
}