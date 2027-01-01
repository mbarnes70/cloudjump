using CloudJump.App;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// FB-12/UT-A: unit tests for the responsive window-sizing math
/// (App.WindowSizing), covering 100%/125%/150% scaling on 1366x768 and
/// 1920x1080 work areas (orchestrator does the live visual verification).
/// UT-A (kanban t_a594a521): the preferred size is now the content-friendly
/// maximum (1200x680 DIP — the whole restructured 3-column MainWindow incl.
/// expanded Settings fits inside it without scrollbars), not the old FB-8
/// compact 960x560. Work-area assumption: full display minus a 48px taskbar
/// (1366x720 / 1920x1032 physical px at 100%).
/// </summary>
public class WindowSizingTests
{
    /// <summary>px -> dip: px * 96 / dpi, truncated.</summary>
    [Theory]
    [InlineData(960, 96, 960)]    // 100%
    [InlineData(1000, 125, 768)] // 1000px at 125% = 768dip
    [InlineData(1440, 150, 921)] // 1440px at 150% = 921dip
    [InlineData(1146, 144, 764)] // 1146px at 144dpi = 764dip
    public void PxToDip_ConvertsAtGivenDpi(int px, uint dpi, int expected)
        => Assert.Equal(expected, App.WindowSizing.PxToDip(px, dpi));

    [Fact]
    public void PxToDip_ZeroDpi_FallsBackToPixels()
        => Assert.Equal(960, App.WindowSizing.PxToDip(960, 0u));

    /// <summary>
    /// Sizing trace, 1366x768 display (work area 1366x720 px):
    ///  - 100% (96dpi):  work = 1366x720 dip -> 1200x680 (content max; the
    ///                   window now opens big enough to show everything)
    ///  - 125% (125dpi): work = 1049x552 dip -> 1049x552 (both below the
    ///                   content max; height 552 < 560 min -> work area wins)
    ///  - 150% (144dpi): work = 910x480 dip  -> 910x480 (work-area-bound on
    ///                   both axes; remaining content reachable via scroll)
    /// </summary>
    [Fact]
    public void ComputeSize_1366x768_Trace()
    {
        // 100%
        Assert.Equal((1200, 680), App.WindowSizing.ComputeSizeDip(1366, 720));
        // 125%: 1366*96/125 = 1049 (truncated), 720*96/125 = 552
        int w125 = App.WindowSizing.PxToDip(1366, 125u);
        int h125 = App.WindowSizing.PxToDip(720, 125u);
        Assert.Equal((1049, 552), App.WindowSizing.ComputeSizeDip(w125, h125));
        // 150%: 1366*96/144 = 910, 720*96/144 = 480
        int w150 = App.WindowSizing.PxToDip(1366, 144u);
        int h150 = App.WindowSizing.PxToDip(720, 144u);
        Assert.Equal((910, 480), App.WindowSizing.ComputeSizeDip(w150, h150));
    }

    /// <summary>
    /// Sizing trace, 1920x1080 display (work area 1920x1032 px):
    /// every scaling caps at the content maximum (1200x680) — the whole app
    /// fits inside that box, so there is no reason to go bigger.
    /// </summary>
    [Fact]
    public void ComputeSize_1920x1080_Trace()
    {
        // 100%
        Assert.Equal((1200, 680), App.WindowSizing.ComputeSizeDip(1920, 1032));
        // 125%: 1920*96/125 = 1474 (truncated), 1032*96/125 = 792
        int w125 = App.WindowSizing.PxToDip(1920, 125u);
        int h125 = App.WindowSizing.PxToDip(1032, 125u);
        Assert.Equal((1200, 680), App.WindowSizing.ComputeSizeDip(w125, h125));
        // 150%: 1920*96/144 = 1280, 1032*96/144 = 688
        int w150 = App.WindowSizing.PxToDip(1920, 144u);
        int h150 = App.WindowSizing.PxToDip(1032, 144u);
        Assert.Equal((1200, 680), App.WindowSizing.ComputeSizeDip(w150, h150));
    }

    /// <summary>
    /// The user's VM work area (192.168.5.79, 144% scaling, boot.log
    /// "workArea=1280x672dip"): the window opens nearly maximized (1200x672)
    /// instead of the old compact 960x560 that forced scrollbars.
    /// </summary>
    [Fact]
    public void ComputeSize_VM_WorkArea_OpensNearlyMaximized()
        => Assert.Equal((1200, 672), App.WindowSizing.ComputeSizeDip(1280, 672));

    /// <summary>Work areas between the minimum and the content maximum: use the work area itself (UT-A).</summary>
    [Theory]
    [InlineData(800, 560, 800, 560)]  // exactly the minimum -> kept
    [InlineData(900, 620, 900, 620)]  // both axes below the content max -> work area wins
    [InlineData(800, 900, 800, 680)]  // width at min, height capped at content max
    public void ComputeSize_WithinMinBounds(int workW, int workH, int expectedW, int expectedH)
    {
        var (w, h) = App.WindowSizing.ComputeSizeDip(workW, workH);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    /// <summary>Tiny work area (smaller than the minimum) wins — window always fits.</summary>
    [Fact]
    public void ComputeSize_WorkAreaBelowMinimum_UsesWorkArea()
    {
        var (w, h) = App.WindowSizing.ComputeSizeDip(500, 400);
        Assert.Equal(500, w);
        Assert.Equal(400, h);
    }

    /// <summary>Never returns zero/negative sizes.</summary>
    [Fact]
    public void ComputeSize_NeverBelowOneDip()
    {
        var (w, h) = App.WindowSizing.ComputeSizeDip(0, 0);
        Assert.True(w >= 1);
        Assert.True(h >= 1);
    }
}
