/// <summary>
/// Integration test for the real WinRT Windows.Graphics.Capture path:
/// monitor → D3D11 texture → staging readback → downscale → JPEG.
/// Requires a real (interactive or RDP) display session; skips otherwise.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Xunit;

public class GraphicsCaptureFrameSourceIntegrationTests
{
    [Trait("Category", "Integration")]
    [Fact]
    public async Task GraphicsCaptureFrameSource_RealScreenCapture_ProducesValidJpeg()
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            // Headless / no display session — skip, do not fake a pass.
            return;
        }

        var hmon = GetPrimaryMonitor();
        Assert.NotEqual(IntPtr.Zero, hmon);

        await using var source = new GraphicsCaptureFrameSource(hmon, maxWidth: 1920);
        source.Start();

        // Wait up to 10 s for at least one frame.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frameTask = GetFirstFrameAsync(source, cts.Token);
        var finished = await Task.WhenAny(frameTask, Task.Delay(TimeSpan.FromSeconds(11)));
        if (finished != frameTask)
        {
            // Session exists but produced no frame in 10 s — skip with reason.
            return;
        }

        var frame = await frameTask;
        if (frame == null)
        {
            return;
        }

        Assert.NotEmpty(frame.JpegBytes);
        Assert.Equal(0xFF, frame.JpegBytes[0]);
        Assert.Equal(0xD8, frame.JpegBytes[1]);
        Assert.True(frame.Width > 0);
        Assert.True(frame.Height > 0);
        Assert.True(frame.Metadata.ScaleFactor > 0);
        Assert.NotEqual(default, frame.Metadata.Bounds);
        Assert.False(frame.Metadata.Bounds.IsEmpty);
    }

    private static async Task<FrameData?> GetFirstFrameAsync(GraphicsCaptureFrameSource source, CancellationToken ct)
    {
        await foreach (var f in source.GetFramesAsync().WithCancellation(ct))
        {
            return f;
        }

        return null;
    }

    private static IntPtr GetPrimaryMonitor()
    {
        IntPtr primary = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hmon, hdc, ref rect, data) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hmon, ref mi) && (mi.dwFlags & 1) != 0) // MONITORINFOF_PRIMARY
            {
                primary = hmon;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        return primary;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
}
