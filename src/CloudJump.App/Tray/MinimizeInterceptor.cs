// FB-8 / T6b: Win32 minimize-button interceptor.
//
// The default WinUI 3 title bar exposes no managed minimize event, so the
// title bar minimize button is intercepted at the Win32 level: subclass the
// main window HWND (comctl32 SetWindowSubclass), catch WM_SYSCOMMAND with
// SC_MINIMIZE, and route it to the tray lifecycle instead of letting the
// window minimize to the taskbar. Every other message forwards to the
// default subclass proc.
//
// Per PROPOSAL-window-ux.md §3.3, if VM verification shows subclassing the
// XAML-island window is unreliable, drop this interceptor and keep X->tray
// as the only minimize path (no custom-title-bar fallback).
using System.Runtime.InteropServices;

namespace CloudJump.App.Tray;

/// <summary>
/// Subclasses a window procedure and routes SC_MINIMIZE to <c>onMinimize</c>.
/// Keep one instance alive for the lifetime of the subclass (the marshalled
/// subclass proc does not root the delegate on its own) and dispose it
/// before the window is destroyed.
/// </summary>
internal sealed class MinimizeInterceptor : IDisposable
{
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;

    // Process-unique subclass id for this window ("CJ" + FB-8 marker).
    private static readonly IntPtr s_subclassId = new(0x434A2001);

    private delegate IntPtr SubclassProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, IntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass);

    private readonly SubclassProcDelegate _proc; // keeps the delegate (and this instance) alive
    private readonly IntPtr _hWnd;
    private readonly Action _onMinimize;
    private bool _disposed;

    public MinimizeInterceptor(IntPtr hWnd, Action onMinimize)
    {
        _hWnd = hWnd;
        _onMinimize = onMinimize;
        _proc = OnSubclassProc;
        bool ok = SetWindowSubclass(hWnd, _proc, s_subclassId, IntPtr.Zero);
        BootLog.Info("MinimizeInterceptor: SetWindowSubclass result=" + ok);
    }

    private IntPtr OnSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData)
    {
        // SC_MINIMIZE occupies the high 12 bits of wParam; the low 4 bits carry flags.
        if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE)
        {
            _onMinimize();
            return IntPtr.Zero; // Swallow: the window never minimizes to the taskbar.
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam, uIdSubclass);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveWindowSubclass(_hWnd, _proc, s_subclassId);
        BootLog.Info("MinimizeInterceptor: subclass removed");
    }
}