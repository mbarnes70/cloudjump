namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

/// <summary>
/// CJ-P2-4: MonitorMetadata must convert Win32 monitor RECTs (Left/Top/Right/Bottom
/// EDGES) into the (x, y, width, height) Rect convention. The old code passed
/// Right/Bottom straight into the width/height slots — correct only for the
/// primary monitor at the origin, and a pixel-leak vector on every other monitor.
/// </summary>
public class MonitorMetadataTests
{
    [Fact]
    public void FromMonitorRect_NonPrimaryMonitor_WidthIsRightMinusLeft()
    {
        // Secondary monitor to the RIGHT of a 1920x1080 primary:
        // rcMonitor = (1920, 0, 3840, 1080). The bug would yield width 3840.
        var rect = MonitorMetadata.FromMonitorRect(1920, 0, 3840, 1080);

        Assert.Equal(1920, rect.X);
        Assert.Equal(0, rect.Y);
        Assert.Equal(3840 - 1920, rect.Width);   // Right - Left
        Assert.Equal(1080 - 0, rect.Height);     // Bottom - Top
        Assert.Equal(1920, rect.Width);          // explicit: NOT Right (3840)
    }

    [Fact]
    public void FromMonitorRect_MonitorAbovePrimary_NegativeOriginAndEdgeDeltas()
    {
        // Monitor placed ABOVE the primary (negative Y, X ending at 0):
        // rcMonitor = (-1280, -1024, 0, 0).
        var rect = MonitorMetadata.FromMonitorRect(-1280, -1024, 0, 0);

        Assert.Equal(-1280, rect.X);
        Assert.Equal(-1024, rect.Y);
        Assert.Equal(1280, rect.Width);  // 0 - (-1280)
        Assert.Equal(1024, rect.Height); // 0 - (-1024)
    }

    [Fact]
    public void FromMonitorRect_PrimaryAtOrigin_UnchangedByFix()
    {
        // The bug was accidentally correct only here — guard the regression.
        var rect = MonitorMetadata.FromMonitorRect(0, 0, 1920, 1080);

        Assert.Equal(0, rect.X);
        Assert.Equal(0, rect.Y);
        Assert.Equal(1920, rect.Width);
        Assert.Equal(1080, rect.Height);
    }

    [Fact]
    public void ForMonitor_InvalidHandle_FallsBackToFrameRects()
    {
        // IntPtr.Zero is not a valid HMONITOR: GetMonitorInfoW must fail and
        // the caller's frame-rect fallback applies (never throws mid-capture).
        var metadata = MonitorMetadata.ForMonitor(IntPtr.Zero, 800, 600);

        Assert.Equal(1.0f, metadata.ScaleFactor);
        Assert.Equal(0, metadata.Bounds.X);
        Assert.Equal(0, metadata.Bounds.Y);
        Assert.Equal(800, metadata.Bounds.Width);
        Assert.Equal(600, metadata.Bounds.Height);
    }
}