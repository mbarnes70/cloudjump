using System.Reflection;
using System.Runtime.InteropServices;
using CloudJump.Voice;
using Xunit;

namespace CloudJump.Voice.Tests;

/// <summary>
/// GEM-P0-1 regression tests for the WinrtMicCapture stop/dispose path:
/// (1) the WAVEHDR array is held by a lifetime pinned GCHandle while capture
/// runs (winmm keeps header addresses after waveInAddBuffer returns), and
/// (2) Stop/Dispose tear down via waveInReset and are safe to repeat.
/// These tests never call Start() (no audio device is guaranteed in CI); they
/// cover the teardown path and the structure of the pin via reflection.
/// </summary>
public class WinrtMicCaptureStopTests
{
    [Fact]
    public void Stop_NeverStarted_IsSafeNoOp()
    {
        using var mic = new WinrtMicCapture();
        mic.Stop();
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void Stop_Twice_SecondStopIsSafeNoOp()
    {
        var mic = new WinrtMicCapture();
        mic.Stop();
        mic.Stop(); // second stop must not throw (e.g. double GCHandle.Free)
        mic.Dispose();
    }

    [Fact]
    public void Dispose_Twice_IsSafeNoOp()
    {
        var mic = new WinrtMicCapture();
        mic.Dispose();
        mic.Dispose();
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void HeadersPin_LifetimePinnedGCHandleField_Exists()
    {
        // GEM-P0-1: the header array must be pinned via a lifetime GCHandle
        // (GCHandleType.Pinned) held in a field, not just for the duration of
        // each P/Invoke call. The field being a GCHandle named _headersPin is
        // the structural marker of that fix.
        var field = typeof(WinrtMicCapture).GetField("_headersPin",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        Assert.Equal(typeof(GCHandle), field!.FieldType);
    }

    [Fact]
    public void WaveInReset_IsDeclaredForStopPath()
    {
        // GEM-P0-1: the stop path must flush queued buffers with waveInReset
        // before unprepare/close.
        var method = typeof(WinrtMicCapture).GetMethod("waveInReset",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var parameters = method!.GetParameters();
        Assert.Single(parameters);
        Assert.Equal(typeof(IntPtr), parameters[0]!.ParameterType);
        Assert.Equal(typeof(int), method.ReturnType);
    }

    [Fact]
    public void WAVEHDR_Layout_IsUnchanged_NoPinRelatedFieldsAdded()
    {
        // The pinned-GCHandle fix must not have altered the WAVEHDR layout
        // (orchestrator: layout-change sub-claim rejected; layout is out of scope).
        var type = typeof(WinrtMicCapture).GetNestedType("WAVEHDR", BindingFlags.NonPublic);
        Assert.NotNull(type);
        Assert.Equal(8, type!.GetFields().Length); // lpData..reserved, exactly as before
        var structLayout = type.StructLayoutAttribute;
        Assert.NotNull(structLayout);
        Assert.Equal(LayoutKind.Sequential, structLayout!.Value);
    }
}
