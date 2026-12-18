using System;
using Xunit;
using CloudJump.Safety;

namespace CloudJump.Safety.Tests;

public class KillSwitchDetectorTests
{
    private static RawInputEvent Esc() => new(RawInputKind.KeyDown, KillSwitchDetector.VkEscape, IntPtr.Zero, 0);
    private static RawInputEvent OtherKey() => new(RawInputKind.KeyDown, 0x41, IntPtr.Zero, 0);
    private static RawInputEvent EscUp() => new(RawInputKind.KeyUp, KillSwitchDetector.VkEscape, IntPtr.Zero, 0);

    [Fact]
    public void FirstEscape_ArmsDoesNotFire()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.OnEscape());
    }

    [Fact]
    public void SecondEscape_WithinWindow_Fires()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.OnEscape());
        now = 500;
        Assert.True(d.OnEscape());
    }

    [Fact]
    public void SecondEscape_OutsideWindow_DoesNotFire_AndReArms()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.OnEscape());   // arm at 0
        now = 1500;
        Assert.False(d.OnEscape());   // 1500-0 > 1000 -> re-arm at 1500
        now = 2000;
        Assert.True(d.OnEscape());    // 2000-1500 <= 1000 -> fire
    }

    [Fact]
    public void ExactlyAtWindow_Fires()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.OnEscape());
        now = 1000;                   // exactly the window boundary
        Assert.True(d.OnEscape());    // <= is inclusive
    }

    [Fact]
    public void NonEscapeKey_Ignores()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.Observe(OtherKey()));
        now = 100;
        Assert.False(d.Observe(OtherKey()));
    }

    [Fact]
    public void KeyUp_Ignores()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.Observe(EscUp()));
        now = 100;
        Assert.False(d.Observe(EscUp()));
    }

    [Fact]
    public void Observe_TwoEscapes_WithinWindow_Fires()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.Observe(Esc()));
        now = 300;
        Assert.True(d.Observe(Esc()));
    }

    [Fact]
    public void Firing_Resets_SoNextEscapeMustReArm()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.OnEscape());   // arm at 0
        now = 500;
        Assert.True(d.OnEscape());    // fire, reset
        now = 600;
        Assert.False(d.OnEscape());   // re-arm at 600 (not an immediate re-fire)
        now = 1200;
        Assert.True(d.OnEscape());    // 1200-600 <= 1000 -> fire
    }

    [Fact]
    public void Reset_ClearsArmedState()
    {
        long now = 0;
        var d = new KillSwitchDetector(1000, () => now);
        Assert.False(d.OnEscape());   // arm at 0
        d.Reset();
        now = 900;
        Assert.False(d.OnEscape());   // after reset this arms (would have fired if 900-0<=1000)
        now = 1000;
        Assert.True(d.OnEscape());    // 1000-900 <= 1000 -> fire
    }

    [Fact]
    public void Constructor_RejectsNonPositiveWindow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new KillSwitchDetector(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KillSwitchDetector(-5));
    }

    [Fact]
    public void WindowMs_IsExposed()
    {
        var d = new KillSwitchDetector(750);
        Assert.Equal(750, d.WindowMs);
    }
}