/// <summary>
/// Builds per-monitor <see cref="FrameMetadata"/> (DPI scale factor + bounds) from an
/// HMONITOR, so captured-frame coordinates map correctly across different-DPI monitors.
/// </summary>
namespace CloudJump.Capture;

using System;
using System.Runtime.InteropServices;

public static class MonitorMetadata
{
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>
    /// Reads scale factor and bounds for a monitor handle. Falls back to 1.0 / empty
    /// bounds if the platform calls fail, rather than throwing mid-capture.
    /// </summary>
    public static FrameMetadata ForMonitor(IntPtr hmonitor, int frameWidth, int frameHeight)
    {
        float scale = 1.0f;
        var bounds = new Rect(0, 0, frameWidth, frameHeight);

        try
        {
            var info = new MONITORINFOEXW();
            info.cbSize = Marshal.SizeOf<MONITORINFOEXW>();
            if (GetMonitorInfoW(hmonitor, ref info))
            {
                // CJ-P2-4: Rect is (x, y, width, height) — the old call site passed
                // Right/Bottom as width/height, which is only correct for the primary
                // monitor at the origin; any other monitor got bogus dimensions and
                // the compositor masked the wrong pixels.
                bounds = FromMonitorRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
            }

            if (GetDpiForMonitor(hmonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                scale = dpiX / 96f;
            }
        }
        catch (DllNotFoundException)
        {
            // Non-desktop session — keep defaults.
        }

        return new FrameMetadata(scale, bounds);
    }

    /// <summary>
    /// Converts a Win32 monitor RECT (Left/Top/Right/Bottom EDGES) into the
    /// (x, y, width, height) <see cref="Rect"/> convention used everywhere else in
    /// CloudJump.Capture. CJ-P2-4: kept as a separate method so the edge-to-extent
    /// conversion is unit-testable without a real HMONITOR.
    /// </summary>
    internal static Rect FromMonitorRect(int left, int top, int right, int bottom) =>
        new(left, top, right - left, bottom - top);
}
