// FB-8 / T6b: Headless-testable state machine for the tray lifecycle.
//
// All WinUI/Win32 types stay out of the decision logic — effects are injected
// as plain delegates and App.xaml.cs wires them to the real WinUI calls
// (AppWindow.Show/Hide, WS_EX_TOOLWINDOW toggles, TrayIcon disposal,
// MainWindow.ShutdownAsync). Decision rules pinned by unit tests
// (tests/CloudJump.App.Tests/TrayLifecycleTests.cs):
//
//   - X (close) and the minimize button both hide to tray from Running;
//     only the FIRST hide shows the one-time balloon tip (user decision).
//   - Tray activation restores only from HiddenToTray (no double-show).
//   - Exit disposes the tray icon BEFORE invoking the T6a shutdown
//     sequence, and the sequence is invoked AT MOST ONCE per process no
//     matter how many Exit/close events arrive; no transition returns to
//     Running once exit has started (PROPOSAL-window-ux.md §3.0/§4.2).
namespace CloudJump.App.Tray;

/// <summary>
/// FB-8: Tray lifecycle states for the window.
/// </summary>
internal enum TrayState
{
    /// <summary>Window is visible.</summary>
    Running,

    /// <summary>Window is hidden; the tray icon is the only UI surface.</summary>
    HiddenToTray,

    /// <summary>Exit started: tray icon disposed, shutdown sequence running.</summary>
    ShuttingDown,

    /// <summary>Shutdown sequence invoked; process termination is in progress.</summary>
    Exited,
}

/// <summary>
/// FB-8: Tray lifecycle state machine with injected effects (pure C#, no
/// WinUI references — headless-testable). Thread-safe: all transitions use
/// Interlocked, so the tray callback window (a separate Win32 message pump)
/// and the UI thread may both drive it.
/// </summary>
internal sealed class TrayLifecycle
{
    private readonly Action _hideToTray;
    private readonly Action _showFromTray;
    private readonly Action _disposeTrayIcon;
    private readonly Action _invokeShutdownSequence;
    private readonly Action? _showFirstMinimizeTip;
    private readonly Action<string> _log; // non-nullable: constructor guarantees the fallback

    private int _state = (int)TrayState.Running;
    private int _exitStarted; // Interlocked guard: the shutdown path runs at most once
    private int _tipShown;    // Interlocked guard: the one-time tip shows at most once

    public TrayState State => (TrayState)Volatile.Read(ref _state);

    public TrayLifecycle(
        Action hideToTray,
        Action showFromTray,
        Action disposeTrayIcon,
        Action invokeShutdownSequence,
        Action? showFirstMinimizeTip = null,
        Action<string>? log = null)
    {
        _hideToTray = hideToTray;
        _showFromTray = showFromTray;
        _disposeTrayIcon = disposeTrayIcon;
        _invokeShutdownSequence = invokeShutdownSequence;
        _showFirstMinimizeTip = showFirstMinimizeTip;
        _log = log ?? (_ => { });
    }

    /// <summary>
    /// Window X pressed (AppWindow.Closing): Running -&gt; HiddenToTray.
    /// Per the FB-9 override this never terminates the process — the tray
    /// Exit menu item is the only real exit path.
    /// </summary>
    public void OnCloseRequested() => RequestHide("close");

    /// <summary>
    /// Minimize button pressed (routed by MinimizeInterceptor): same path as
    /// X — the window never minimizes to the taskbar.
    /// </summary>
    public void OnMinimizeRequested() => RequestHide("minimize");

    private void RequestHide(string source)
    {
        if (Interlocked.CompareExchange(ref _state, (int)TrayState.HiddenToTray, (int)TrayState.Running)
            != (int)TrayState.Running)
        {
            return; // Already hidden, or shutdown started — never re-hide/revive here.
        }

        _log("[tray] " + source + ": window hidden to tray");
        _hideToTray();

        // User decision (T6b): one-time balloon tip on the first minimize so
        // the user discovers that the tray Exit item is the real exit path.
        if (Interlocked.Exchange(ref _tipShown, 1) == 0 && _showFirstMinimizeTip is not null)
        {
            _showFirstMinimizeTip();
        }
    }

    /// <summary>
    /// Tray left/double-click, tray menu "Open", or second-instance relaunch:
    /// HiddenToTray -&gt; Running. No-op while Running (no double-show) or
    /// while exiting.
    /// </summary>
    public void OnActivateRequested()
    {
        if (Interlocked.CompareExchange(ref _state, (int)TrayState.Running, (int)TrayState.HiddenToTray)
            != (int)TrayState.HiddenToTray)
        {
            return;
        }

        _log("[tray] window restored from tray");
        _showFromTray();
    }

    /// <summary>
    /// Tray "Exit": dispose the tray icon, then invoke the T6a clean shutdown
    /// sequence (MainWindow.ShutdownAsync) — EXACTLY ONCE per process.
    /// Re-entrancy note (PROPOSAL-window-ux.md §4.2): the sequence's final
    /// step terminates the app, which closes windows and fires
    /// MainWindow.OnWindowClosed -&gt; a second ShutdownAsync call. This guard
    /// keeps the tray path from adding to that; MainWindow's own Interlocked
    /// guard is the second line of defense.
    /// </summary>
    public void OnExitRequested()
    {
        if (Interlocked.Exchange(ref _exitStarted, 1) == 1)
        {
            return; // Shutdown already started or completed — no-op.
        }

        Interlocked.Exchange(ref _state, (int)TrayState.ShuttingDown);
        _log("[tray] exit requested: disposing tray icon, then invoking clean shutdown");
        _disposeTrayIcon();
        _invokeShutdownSequence();
        Interlocked.Exchange(ref _state, (int)TrayState.Exited);
    }
}