// CJ-P2-16: resolve a caller-supplied session target (HWND or process name) to a
// window handle ONCE at session start, so the session is not silently retargeted
// to whatever the foreground window happens to be at each action.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CloudJump.Mcp.Session;

/// <summary>
/// Resolves a session-start target specification to a top-level window handle.
/// Accepted forms:
///  - a decimal/integer HWND string (e.g. "197094"),
///  - a process name (e.g. "notepad") — resolved to the first visible top-level
///    window of a running process with that (case-insensitive) name.
/// Throws <see cref="ArgumentException"/> with a key-free, human-readable message
/// when the target cannot be resolved, so the session start fails fast instead of
/// silently falling back to the foreground window.
/// </summary>
internal static class McpTargetResolver
{
    public static IntPtr Resolve(string target)
    {
        var trimmed = target?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException("Target must be a window handle (decimal integer) or a process name; got an empty value.");
        }

        if (long.TryParse(trimmed, out long hwndValue))
        {
            if (hwndValue <= 0)
            {
                throw new ArgumentException($"Target HWND '{trimmed}' must be a positive integer.");
            }

            var hwnd = new IntPtr(hwndValue);
            if (!IsWindow(hwnd))
            {
                throw new ArgumentException($"No live window with HWND {hwndValue} exists (IsWindow returned false).");
            }
            return hwnd;
        }

        var resolved = FindWindowByProcessName(trimmed);
        if (resolved == IntPtr.Zero)
        {
            throw new ArgumentException(
                $"No visible top-level window found for process name '{trimmed}'. " +
                "Start the application first, or pass a decimal HWND instead.");
        }
        return resolved;
    }

    private static IntPtr FindWindowByProcessName(string processName)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true; // keep enumerating

            if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return true;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (string.Equals(proc.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                {
                    found = hwnd;
                    return false; // stop
                }
            }
            catch (ArgumentException)
            {
                // Process exited between EnumWindows and GetProcessById — keep going.
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);
}
