using System.Collections.Concurrent;
using System.Drawing;
using System.Reflection;
using CloudJump.App.Overlay;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// CJ-CR-2 regression tests for <see cref="ScreenOverlayWindow"/>:
///  1. the 400 ms pulse timer's WM_TIMER is actually handled by the message loop
///     (previously it fell through to DefWindowProc and was silently dropped);
///  2. the paint surface / DIB section is allocated once and reused across
///     repaints (previously every repaint allocated a fresh full-desktop bitmap);
///  3. drawing happens in the transformed bitmap space (virtual-desktop origin),
///     so highlights land on the right pixels on multi-monitor setups.
///
/// These tests create a real overlay HWND on the test machine's desktop
/// (the class is a process-wide singleton on its own message-pump thread),
/// so they require an interactive Windows session.
/// </summary>
[Collection(nameof(OverlayWindowCollection))] // CJ-PARITY-1S: Dispose() tears down the shared ScreenOverlayWindow singleton — must not run in parallel with OverlayAnnotationTests
public sealed class ScreenOverlayWindowTimerTests : IDisposable
{
    private readonly ConcurrentQueue<string> _diag = new();
    private readonly ScreenOverlayWindow _overlay;

    public ScreenOverlayWindowTimerTests()
    {
        _overlay = ScreenOverlayWindow.GetOrCreate();
        ScreenOverlayWindow.Diag = _diag.Enqueue;
    }

    public void Dispose()
    {
        _overlay.Hide();
        ScreenOverlayWindow.Diag = null;
        _overlay.Dispose();
    }

    /// <summary>
    /// Code-path existence check (the minimal bar from CJ-CR-2): the type must
    /// define the WM_TIMER constant, and the handler / DIB-reuse code paths must
    /// be present on the class.
    /// </summary>
    [Fact]
    public void WmTimerAndDibReuseCodePathsExist()
    {
        var t = typeof(ScreenOverlayWindow);

        var wmTimer = t.GetField("WmTimer", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(wmTimer);
        Assert.Equal(0x0113, Convert.ToInt32(wmTimer.GetRawConstantValue()));

        Assert.NotNull(t.GetMethod("HandleRepaintTimer", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(t.GetMethod("EnsurePaintSurface", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(t.GetMethod("DisposePaintSurface", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(t.GetMethod("HandleDisplayChange", BindingFlags.NonPublic | BindingFlags.Instance));
    }

    /// <summary>
    /// Behavioral check for fix #1: while the overlay is visible the 400 ms
    /// pulse timer must drive repeated repaints. The first repaint happens
    /// synchronously on SetState; each subsequent "ULW result=" diag line after
    /// that is a timer tick. Before the fix only the synchronous repaint ever
    /// ran, so the count would have stayed at 1.
    /// </summary>
    [Fact]
    public void PulseTimerRepaintsWhileVisible()
    {
        _diag.Clear();
        _overlay.SetState(OverlayAgentState.Thinking);
        // Wait for at least 3 timer ticks (400 ms each) plus invoke drain.
        Thread.Sleep(1600);

        var lines = _diag.ToArray();
        var ulw = lines.Count(l => l.StartsWith("ULW result=", StringComparison.Ordinal));
        Assert.True(ulw >= 2,
            $"expected >=2 ULW repaints (synchronous show + >=1 pulse tick), saw {ulw}; last diag lines: [{string.Join(" | ", lines.TakeLast(10))}]");
    }

    /// <summary>
    /// Fix #3: after a size-stable period the paint surface must be a single
    /// allocation — additional repaints (highlight changes, pulse ticks) must
    /// not reallocate the bitmap / DIB section.
    /// </summary>
    [Fact]
    public void PaintSurfaceIsReusedAcrossRepaints()
    {
        _overlay.SetState(OverlayAgentState.Acting);
        Thread.Sleep(1200); // let several pulse ticks run
        int allocsAfterShow = _overlay.SurfaceAllocationCountForTests;
        var surface = _overlay.PaintSurfaceForTests;
        Assert.NotNull(surface);

        _overlay.ShowElementHighlight("#1", new Rectangle(200, 200, 80, 50));
        Thread.Sleep(1200); // more ticks + highlight repaints

        Assert.True(allocsAfterShow == _overlay.SurfaceAllocationCountForTests,
            "a size-stable overlay must not reallocate its paint surface / DIB section");
        Assert.Same(surface, _overlay.PaintSurfaceForTests);
    }

    /// <summary>
    /// Fix #2 (as far as a single-monitor CI box can verify): after a repaint,
    /// the highlight's border pixels must exist in the paint surface at
    /// (physical coord - virtualBounds origin). With a negative virtual-desktop
    /// origin the un-transformed drawing would land off-bitmap and every
    /// sampled pixel would be transparent.
    /// </summary>
    [Fact]
    public void HighlightLandsInTransformedBitmapSpace()
    {
        _overlay.SetState(OverlayAgentState.Hidden);
        _overlay.ShowElementHighlight("#1", new Rectangle(200, 200, 80, 50));
        Thread.Sleep(700); // invoke drain + one repaint

        // Sample a few points on the rectangle's border. Retry to avoid
        // racing a concurrent pulse repaint (GDI+ bitmap locks).
        static Color SamplePoint(Bitmap surface, int x, int y)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    return surface.GetPixel(x, y);
                }
                catch (Exception)
                {
                    Thread.Sleep(200); // bitmap briefly locked by a repaint
                }
            }
            return Color.Empty;
        }

        Bitmap? surface = null;
        for (int i = 0; i < 5 && surface is null; i++)
        {
            surface = _overlay.PaintSurfaceForTests;
            if (surface is null) Thread.Sleep(200);
        }
        Assert.NotNull(surface);

        var corner = SamplePoint(surface!, 200, 200);
        var topEdge = SamplePoint(surface!, 240, 200);
        var leftEdge = SamplePoint(surface!, 200, 225);
        Assert.True(corner.A > 0 || topEdge.A > 0 || leftEdge.A > 0,
            $"expected a non-transparent highlight border at local (200,200)/(240,200)/(200,225); got A=({corner.A},{topEdge.A},{leftEdge.A})");
    }
}
