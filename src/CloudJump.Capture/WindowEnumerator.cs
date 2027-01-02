/// <summary>
/// Best-effort top-level window enumeration (Z-order via EnumWindows) used for
/// capture-policy enforcement on whole-desktop frames (CJ-P2-9: mask refused
/// top-level windows) and private-mode occlusion (CJ-P2-10: subtract higher-Z
/// windows overlapping the target rects).
/// </summary>
/// <remarks>
/// LIMITATIONS (documented best-effort, per CJ-P2-10):
/// <list type="bullet">
/// <item>EnumWindows is capped at <see cref="MaxWindows"/> windows per pass.</item>
/// <item>Only top-level windows are considered; child/owned windows inherit
/// their parent's Z-band, so they do not change occlusion results.</item>
/// <item>Cloaked windows (DWMWA_CLOAKED: suspended UWP apps, other virtual
/// desktops) are skipped; a DWM failure is treated as "assume visible".</item>
/// <item>Process names are resolved via OpenProcess +
/// QueryFullProcessImageNameW and cached per PID for a few seconds; a PID
/// whose name cannot be resolved yields an empty string (treated as unknown,
/// i.e. NOT refused — over-masking on unknown names would blank the whole
/// desktop, which is worse than the status quo).</item>
/// <item>Enumeration failures (non-interactive session) yield an empty list
/// and never throw — callers fall back to their previous behavior.</item>
/// </list>
/// </remarks>
namespace CloudJump.Capture;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>A visible top-level window with screen-coordinate bounds and process identity.</summary>
public readonly record struct TopLevelWindowInfo
{
    // Explicit parameterless ctor: property initializers on a struct require one (CS8983).
    public TopLevelWindowInfo() { }

    /// <summary>Top-level window handle (HWND).</summary>
    public nint Handle { get; init; }

    /// <summary>Window bounds in virtualized screen coordinates (x, y, width, height).</summary>
    public Rect Bounds { get; init; }

    /// <summary>Owning process id (0 when unavailable).</summary>
    public int ProcessId { get; init; }

    /// <summary>Process name without extension ("" when it could not be resolved).</summary>
    public string ProcessName { get; init; } = string.Empty;

    /// <summary>Window title ("" when unavailable; captions can be empty).</summary>
    public string Title { get; init; } = string.Empty;
}

/// <summary>
/// Enumerates top-level Windows windows in Z-order (EnumWindows enumerates
/// topmost-first). Pure best-effort: every failure mode degrades to "no
/// windows found" instead of throwing into the capture pipeline.
/// </summary>
public static class WindowEnumerator
{
    /// <summary>Upper bound on windows examined per enumeration pass (bounded work per frame).</summary>
    public const int MaxWindows = 256;

    private const int DWMWA_CLOAKED = 14;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const long ProcessNameCacheTtlMs = 2000;
    private const int ProcessNameCacheMaxEntries = 512;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    // PID -> (name, cache timestamp). Bounded + TTL'd so per-frame enumeration
    // does not hammer OpenProcess for unchanged windows.
    private static readonly Dictionary<uint, (string Name, long Ticks)> ProcessNameCache = new();
    private static readonly object ProcessNameCacheLock = new();

    /// <summary>
    /// Enumerates visible top-level windows in Z-order (topmost first), capped
    /// at <see cref="MaxWindows"/>. Never throws; on failure returns an empty list.
    /// </summary>
    public static IReadOnlyList<TopLevelWindowInfo> EnumerateTopLevelWindows()
    {
        var results = new List<TopLevelWindowInfo>();
        try
        {
            EnumWindowsProc callback = (hwnd, _) =>
            {
                if (results.Count >= MaxWindows)
                {
                    return false; // stop enumeration (EnumWindows halts on false)
                }
                if (!IsWindowVisible(hwnd))
                {
                    return true;
                }
                if (IsCloaked(hwnd))
                {
                    return true; // suspended UWP / other virtual desktop: not on screen
                }
                if (!GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top)
                {
                    return true; // zero-area or failing windows carry no capturable pixels
                }

                GetWindowThreadProcessId(hwnd, out var pid);
                results.Add(new TopLevelWindowInfo
                {
                    Handle = hwnd,
                    Bounds = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top),
                    ProcessId = (int)pid,
                    ProcessName = GetProcessName(pid),
                    Title = GetTitle(hwnd)
                });
                return true;
            };
            EnumWindows(callback, 0);
        }
        catch (Exception)
        {
            // Best-effort: anything going wrong yields whatever was collected.
        }
        return results;
    }

    /// <summary>
    /// CJ-P2-10: returns the screen-coordinate rects of visible top-level windows
    /// ABOVE <paramref name="targetHwnd"/> in Z-order that intersect
    /// <paramref name="targetBounds"/> — i.e. the windows whose pixels cover the
    /// target window on screen and must be subtracted from the target rects.
    /// Windows whose process matches <paramref name="excludeProcessName"/>
    /// (case-insensitive, when non-empty) are NOT treated as occluders: they
    /// belong to the target app itself (e.g. its own dialogs) and their content
    /// is legitimately part of the private-mode target.
    /// LIMITATION: when <paramref name="targetHwnd"/> is not found in the
    /// enumeration (stale/closed handle), no occlusion info is available and an
    /// empty list is returned (the target is assumed unoccluded).
    /// </summary>
    public static IReadOnlyList<Rect> GetOccludingRects(nint targetHwnd, Rect targetBounds, string? excludeProcessName = null)
    {
        var occluders = new List<Rect>();
        if (targetHwnd == 0 || targetBounds.IsEmpty)
        {
            return occluders;
        }

        try
        {
            var targetFound = false;
            EnumWindowsProc callback = (hwnd, _) =>
            {
                // EnumWindows visits windows topmost-first: everything enumerated
                // BEFORE the target sits above it in Z-order.
                if (targetFound)
                {
                    return false; // past the target: everything left is below it
                }
                if (hwnd == targetHwnd)
                {
                    targetFound = true;
                    return false;
                }
                if (!IsWindowVisible(hwnd) || IsCloaked(hwnd))
                {
                    return true;
                }
                if (!GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top)
                {
                    return true;
                }

                var rect = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                if (!Intersects(rect, targetBounds))
                {
                    return true; // does not cover any part of the target
                }

                if (!string.IsNullOrEmpty(excludeProcessName))
                {
                    GetWindowThreadProcessId(hwnd, out var pid);
                    if (string.Equals(GetProcessName(pid), excludeProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true; // target app's own window: legitimate content
                    }
                }

                occluders.Add(rect);
                return true;
            };
            EnumWindows(callback, 0);
            if (!targetFound)
            {
                // Target handle not in the enumeration (stale/closed): no Z-order
                // position could be determined — degrade to "assume unoccluded"
                // rather than masking everything above an unknown window.
                occluders.Clear();
            }
        }
        catch (Exception)
        {
            // Best-effort: degrade to "no known occluders".
        }
        return occluders;
    }

    /// <summary>Axis-aligned rectangle overlap test (strict: touching edges do not overlap).</summary>
    internal static bool Intersects(Rect a, Rect b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width &&
        a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private static bool IsCloaked(nint hwnd)
    {
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch (Exception)
        {
            return false; // DWM unavailable — assume visible rather than skip everything
        }
    }

    private static string GetTitle(nint hwnd)
    {
        try
        {
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0)
            {
                return string.Empty;
            }
            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string GetProcessName(uint pid)
    {
        if (pid == 0)
        {
            return string.Empty;
        }

        long now = Environment.TickCount64;
        lock (ProcessNameCacheLock)
        {
            if (ProcessNameCache.TryGetValue(pid, out var cached) && now - cached.Ticks < ProcessNameCacheTtlMs)
            {
                return cached.Name;
            }
        }

        string name = QueryProcessName(pid);
        lock (ProcessNameCacheLock)
        {
            if (ProcessNameCache.Count > ProcessNameCacheMaxEntries)
            {
                ProcessNameCache.Clear(); // bounded: PID reuse + long runs must not grow it
            }
            ProcessNameCache[pid] = (name, now);
        }
        return name;
    }

    private static string QueryProcessName(uint pid)
    {
        try
        {
            IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
            {
                return string.Empty;
            }
            try
            {
                var sb = new StringBuilder(512);
                uint size = (uint)sb.Capacity;
                if (QueryFullProcessImageNameW(handle, 0, sb, ref size))
                {
                    return Path.GetFileNameWithoutExtension(sb.ToString());
                }
                return string.Empty;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}