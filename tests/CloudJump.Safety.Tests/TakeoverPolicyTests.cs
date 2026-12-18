using System;
using Xunit;
using CloudJump.Safety;
using CloudJump.Core.Settings;

namespace CloudJump.Safety.Tests;

public class TakeoverPolicyTests
{
    private const uint OurTag = 0x434A0002;

    private static RawInputEvent Move(IntPtr extra = default) => new(RawInputKind.MouseMove, 0, extra, 0);
    private static RawInputEvent KeyDown(uint vk = 0x41, IntPtr extra = default) => new(RawInputKind.KeyDown, vk, extra, 0);
    private static RawInputEvent Wheel() => new(RawInputKind.Wheel, 0, IntPtr.Zero, 0);
    private static RawInputEvent KeyUp() => new(RawInputKind.KeyUp, 0x41, IntPtr.Zero, 0);
    private static RawInputEvent MouseUp() => new(RawInputKind.MouseUp, 0, IntPtr.Zero, 0);

    [Fact]
    public void ModeAllowsTakeover_OnlyDrive()
    {
        Assert.True(TakeoverPolicy.ModeAllowsTakeover(SessionMode.Drive));
        Assert.False(TakeoverPolicy.ModeAllowsTakeover(SessionMode.Background));
        Assert.False(TakeoverPolicy.ModeAllowsTakeover(SessionMode.Guide));
        Assert.False(TakeoverPolicy.ModeAllowsTakeover(SessionMode.DryRun));
    }

    [Fact]
    public void Drive_BatchActive_UserMove_IsTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        Assert.True(p.IsTakeover(SessionMode.Drive, batchActive: true, Move()));
    }

    [Fact]
    public void Drive_BatchActive_UserKeyDown_IsTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        Assert.True(p.IsTakeover(SessionMode.Drive, batchActive: true, KeyDown()));
    }

    [Fact]
    public void Drive_BatchActive_Wheel_IsTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        Assert.True(p.IsTakeover(SessionMode.Drive, batchActive: true, Wheel()));
    }

    [Fact]
    public void Drive_NoBatch_NotTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        Assert.False(p.IsTakeover(SessionMode.Drive, batchActive: false, Move()));
    }

    [Fact]
    public void NonDrive_Mode_NotTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        Assert.False(p.IsTakeover(SessionMode.Background, batchActive: true, Move()));
        Assert.False(p.IsTakeover(SessionMode.Guide, batchActive: true, Move()));
        Assert.False(p.IsTakeover(SessionMode.DryRun, batchActive: true, Move()));
    }

    [Fact]
    public void TaggedInput_IsNotTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        var tagged = Move(new IntPtr(unchecked((int)OurTag)));
        Assert.False(p.IsTakeover(SessionMode.Drive, batchActive: true, tagged));
    }

    [Fact]
    public void KeyUp_And_MouseUp_AreNotTakeover()
    {
        var p = new TakeoverPolicy(OurTag);
        Assert.False(p.IsTakeover(SessionMode.Drive, batchActive: true, KeyUp()));
        Assert.False(p.IsTakeover(SessionMode.Drive, batchActive: true, MouseUp()));
    }

    [Fact]
    public void NoTagConfigured_DoesNotFilter()
    {
        var p = new TakeoverPolicy(ourTag: null);
        // With no tag, events carrying any extraInfo are still treated as user activity.
        Assert.True(p.IsTakeover(SessionMode.Drive, batchActive: true, Move(new IntPtr(0x1234))));
    }
}