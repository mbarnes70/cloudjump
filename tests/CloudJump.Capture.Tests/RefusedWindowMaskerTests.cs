namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

/// <summary>
/// CJ-P2-9 / CJ-P2-10 support: window enumeration and refused-window masking.
/// Geometry + decision logic are tested deterministically (injectable window
/// list); live enumeration is smoke-tested for the "never throws" contract.
/// </summary>
public class RefusedWindowMaskerTests
{
    private static TopLevelWindowInfo Win(nint handle, Rect bounds, string process, string title = "") =>
        new() { Handle = handle, Bounds = bounds, ProcessId = 1234, ProcessName = process, Title = title };

    private static System.Drawing.Bitmap MakeWhiteBitmap(int w, int h)
    {
        var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            g.FillRectangle(brush, 0, 0, w, h);
        }
        return bmp;
    }

    private static System.Drawing.Color GetPixel(System.Drawing.Bitmap bmp, int x, int y) =>
        bmp.GetPixel(x, y);

    // Color equality includes an internal state flag (Color.Black !=
    // Color.FromArgb(255,0,0,0) despite identical ARGB), so compare ToArgb().
    private static void AssertPixel(System.Drawing.Bitmap bmp, int x, int y, System.Drawing.Color expected) =>
        Assert.Equal(expected.ToArgb(), GetPixel(bmp, x, y).ToArgb());

    // ---- CJ-P2-4-style geometry: screen rect -> pixel rect ----

    [Fact]
    public void MapScreenRectToPixelRect_IdentityScale()
    {
        var r = RefusedWindowMasker.MapScreenRectToPixelRect(new Rect(10, 20, 30, 40), 0, 0, 1f, 1f);
        Assert.Equal(10, r.X);
        Assert.Equal(20, r.Y);
        Assert.Equal(30, r.Width);
        Assert.Equal(40, r.Height);
    }

    [Fact]
    public void MapScreenRectToPixelRect_NegativeOrigin()
    {
        // Secondary monitor left of primary: origin (-1920, 0).
        var r = RefusedWindowMasker.MapScreenRectToPixelRect(new Rect(-1820, 100, 100, 50), -1920, 0, 1f, 1f);
        Assert.Equal(100, r.X);
        Assert.Equal(100, r.Y);
        Assert.Equal(100, r.Width);
        Assert.Equal(50, r.Height);
    }

    [Fact]
    public void MapScreenRectToPixelRect_Downscale()
    {
        // 3840-wide screen downscaled to 1920: scale 0.5.
        var r = RefusedWindowMasker.MapScreenRectToPixelRect(new Rect(100, 100, 200, 200), 0, 0, 0.5f, 0.5f);
        Assert.Equal(50, r.X);
        Assert.Equal(50, r.Y);
        Assert.Equal(100, r.Width);
        Assert.Equal(100, r.Height);
    }

    [Fact]
    public void MapScreenRectToPixelRect_FractionalEdges_OverMasksNeverUnderMasks()
    {
        // Floor/ceil: a rect with fractional edges must cover every touched pixel.
        var r = RefusedWindowMasker.MapScreenRectToPixelRect(new Rect(0.5f, 0.5f, 1.2f, 1.2f), 0, 0, 1f, 1f);
        Assert.Equal(0, r.X);      // floor(0.5)
        Assert.Equal(0, r.Y);
        Assert.Equal(2, r.Width);  // ceil(1.7) - 0
        Assert.Equal(2, r.Height);
    }

    // ---- CJ-P2-9 decision logic ----

    [Fact]
    public void IsRefused_TerminalWindows_AreRefusedByHardRefusals()
    {
        Assert.True(RefusedWindowMasker.IsRefused(Win(1, new Rect(0, 0, 100, 100), "WindowsTerminal"), null));
        Assert.True(RefusedWindowMasker.IsRefused(Win(2, new Rect(0, 0, 100, 100), "Code"), null));
        Assert.True(RefusedWindowMasker.IsRefused(Win(3, new Rect(0, 0, 100, 100), "conhost"), null));
    }

    [Fact]
    public void IsRefused_NormalApp_WithoutPolicy_IsNotRefused()
    {
        Assert.False(RefusedWindowMasker.IsRefused(Win(4, new Rect(0, 0, 100, 100), "notepad"), null));
    }

    [Fact]
    public void IsRefused_UserExcludeList_Applies()
    {
        var policy = new ExcludeListCapturePolicy(new[] { "notepad" });
        Assert.True(RefusedWindowMasker.IsRefused(Win(5, new Rect(0, 0, 100, 100), "notepad"), policy));
        Assert.False(RefusedWindowMasker.IsRefused(Win(6, new Rect(0, 0, 100, 100), "chrome"), policy));
    }

    [Fact]
    public void IsRefused_UnknownProcessName_IsNotRefused()
    {
        // Empty name = unresolvable: over-masking on unknown names would blank
        // the whole desktop, so unknown is treated as allowed (documented).
        Assert.False(RefusedWindowMasker.IsRefused(Win(7, new Rect(0, 0, 100, 100), ""), null));
    }

    // ---- CJ-P2-9 masking application ----

    [Fact]
    public void MaskRefusedWindows_MasksRefusedOnly_LeavesAllowedVisible()
    {
        using var bmp = MakeWhiteBitmap(100, 100);
        var windows = new[]
        {
            Win(10, new Rect(10, 10, 20, 20), "WindowsTerminal"), // refused -> black
            Win(11, new Rect(50, 50, 20, 20), "notepad")          // allowed -> stays white
        };

        var masked = RefusedWindowMasker.MaskRefusedWindows(windows, bmp, null, 0, 0, 1f, 1f);

        Assert.Equal(1, masked);
        AssertPixel(bmp, 15, 15, System.Drawing.Color.Black);
        AssertPixel(bmp, 55, 55, System.Drawing.Color.White);
        AssertPixel(bmp, 29, 29, System.Drawing.Color.Black); // inside refused rect
        AssertPixel(bmp, 31, 31, System.Drawing.Color.White); // just outside
    }

    [Fact]
    public void MaskRefusedWindows_ScaledBitmap_MapsScreenRects()
    {
        // 50x50 bitmap covering a 100x100 screen region at origin (0,0): scale 0.5.
        using var bmp = MakeWhiteBitmap(50, 50);
        var windows = new[] { Win(12, new Rect(20, 20, 40, 40), "Code") };

        var masked = RefusedWindowMasker.MaskRefusedWindows(windows, bmp, null, 0, 0, 0.5f, 0.5f);

        Assert.Equal(1, masked);
        AssertPixel(bmp, 15, 15, System.Drawing.Color.Black); // (20..60)*0.5 = 10..30
        AssertPixel(bmp, 35, 15, System.Drawing.Color.White);
    }

    [Fact]
    public void MaskRefusedWindows_OriginFarAway_MasksNothing()
    {
        // Bitmap positioned far from any real window: every window maps off-bitmap.
        using var bmp = MakeWhiteBitmap(10, 10);
        var windows = new[] { Win(13, new Rect(0, 0, 1920, 1080), "WindowsTerminal") };

        var masked = RefusedWindowMasker.MaskRefusedWindows(windows, bmp, null, 1_000_000, 1_000_000, 1f, 1f);

        Assert.Equal(0, masked);
        AssertPixel(bmp, 5, 5, System.Drawing.Color.White);
    }

    [Fact]
    public void MaskRefusedWindows_DegenerateScale_MasksNothing()
    {
        using var bmp = MakeWhiteBitmap(10, 10);
        var windows = new[] { Win(14, new Rect(0, 0, 10, 10), "WindowsTerminal") };

        Assert.Equal(0, RefusedWindowMasker.MaskRefusedWindows(windows, bmp, null, 0, 0, 0f, 1f));
        AssertPixel(bmp, 5, 5, System.Drawing.Color.White);
    }
}

/// <summary>
/// Live-enumeration smoke tests: the contract is "never throws, degrades to
/// empty". Deterministic assertions are limited to what any Windows desktop
/// guarantees (visible windows have non-zero rects).
/// </summary>
public class WindowEnumeratorTests
{
    [Fact]
    public void EnumerateTopLevelWindows_NeverThrows_AndWindowsHaveSaneBounds()
    {
        var windows = WindowEnumerator.EnumerateTopLevelWindows();

        Assert.NotNull(windows);
        Assert.InRange(windows.Count, 0, WindowEnumerator.MaxWindows);
        foreach (var w in windows)
        {
            Assert.False(w.Bounds.IsEmpty);
            Assert.NotEqual(0, (long)w.Handle);
        }
    }

    [Fact]
    public void GetOccludingRects_ZeroHandle_ReturnsEmpty()
    {
        var occluders = WindowEnumerator.GetOccludingRects(0, new Rect(0, 0, 100, 100));
        Assert.Empty(occluders);
    }

    [Fact]
    public void GetOccludingRects_EmptyTargetBounds_ReturnsEmpty()
    {
        var occluders = WindowEnumerator.GetOccludingRects((nint)42, Rect.Empty);
        Assert.Empty(occluders);
    }

    [Fact]
    public void GetOccludingRects_UnknownHandle_ReturnsEmpty_AndNeverThrows()
    {
        // Handle 42 is not a real top-level window: no Z-order position can be
        // determined, so the documented degradation is "assume unoccluded".
        var occluders = WindowEnumerator.GetOccludingRects((nint)42, new Rect(0, 0, 1920, 1080));
        Assert.Empty(occluders);
    }

    [Theory]
    [InlineData(0, 0, 10, 10, 5, 5, 10, 10, true)]   // overlapping
    [InlineData(0, 0, 10, 10, 10, 0, 5, 5, false)]   // touching edges: NOT overlapping
    [InlineData(0, 0, 10, 10, 20, 20, 5, 5, false)]  // disjoint
    [InlineData(-5, -5, 10, 10, 0, 0, 5, 5, true)]   // negative coords overlap
    public void Intersects_StrictOverlapSemantics(
        int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh, bool expected)
    {
        Assert.Equal(expected, WindowEnumerator.Intersects(new Rect(ax, ay, aw, ah), new Rect(bx, by, bw, bh)));
    }
}