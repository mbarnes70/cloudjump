using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using CloudJump.App.Tray;

namespace CloudJump.App;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstance;
    private TrayIcon? _tray;
    private MainWindow? _mainWindow;
    private TrayLifecycle? _trayLifecycle;
    private MinimizeInterceptor? _minimizeInterceptor;

    // FB-8: compact default window size in DIPs (PROPOSAL-window-ux.md §3.6).
    // Replaces the old 1200x600 default and the hardcoded 1800x600
    // physical-pixel enforcement (which assumed 150% display scaling).
    private const int CompactWidthDip = 960;
    private const int CompactHeightDip = 560;

    /// <summary>
    /// FB-12/UT-A: responsive window sizing math, factored out as a pure
    /// static helper so it is unit-testable without a live window (tests/
    /// CloudJump.App.Tests/WindowSizingTests.cs). The rule: prefer the
    /// content-friendly maximum (UT-A: 1200x680 DIP — the whole app incl.
    /// expanded Settings fits inside that box with the 3-column MainWindow),
    /// clamp to the monitor work area, but never go BELOW the 800x560
    /// minimum unless the work area itself is smaller — in that case the
    /// work area wins so the window always fits on screen (any remaining
    /// overflow is reachable via the MainWindow ScrollViewer).
    /// UT-A history: the old FB-8 compact 960x560 cap forced scrollbars on
    /// every display big enough to show the content without them.
    /// All inputs/outputs in DIPs; the caller converts work-area physical
    /// pixels to DIPs with the window's actual DPI (same conversion the
    /// SetWindowPos path uses, so DPI handling stays consistent).
    /// </summary>
    public static class WindowSizing
    {
        public const int MinWidthDip = 800;
        public const int MinHeightDip = 560;

        // UT-A: content-friendly maximum. 1200x680 DIP fits the entire
        // restructured MainWindow (3 columns + status row, Settings
        // expanded) without scrollbars; the cap keeps the window from
        // stretching edge-to-edge on very large displays.
        public const int ContentMaxWidthDip = 1200;
        public const int ContentMaxHeightDip = 680;

        /// <summary>Converts physical pixels to DIPs at the given DPI.</summary>
        public static int PxToDip(int px, uint dpi)
            => dpi == 0 ? px : (int)((long)px * 96 / dpi);

        /// <summary>Returns (widthDip, heightDip) for the given work area.</summary>
        public static (int Width, int Height) ComputeSizeDip(int workAreaWidthDip, int workAreaHeightDip)
        {
            int w = workAreaWidthDip >= MinWidthDip
                ? Math.Min(ContentMaxWidthDip, workAreaWidthDip)
                : workAreaWidthDip;
            int h = workAreaHeightDip >= MinHeightDip
                ? Math.Min(ContentMaxHeightDip, workAreaHeightDip)
                : workAreaHeightDip;
            return (Math.Max(w, 1), Math.Max(h, 1));
        }
    }

    public App()
    {
        InitializeComponent();
        // FB-17 crash logger (defensive): WinUI 3 has no WPF-style
        // DispatcherUnhandledException; Application.UnhandledException IS the
        // dispatcher-thread unhandled-exception hook (fires for exceptions on
        // the UI dispatcher, including async void handler failures). Paired
        // with TaskScheduler.UnobservedTaskException for background tasks.
        // Both write to BootLog so future crashes are diagnosed, not silent.
        UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        BootLog.Info("OnLaunched: start");

        // --- Single-instance guard -------------------------------------
        _singleInstance = new SingleInstanceGuard();
        _mainWindow = new MainWindow();
        BootLog.Info("OnLaunched: MainWindow created");

        // FB-8 §3.4: a second-instance relaunch now routes through the same
        // centralized restore path (RestoreFromTray) as tray click / menu Open.
        if (!_singleInstance.TryAcquire(_mainWindow, RestoreFromTray))
        {
            // Another instance owns the app; it has been signaled to activate.
            BootLog.Info("OnLaunched: second instance, exiting");
            Exit();
            return;
        }
        BootLog.Info("OnLaunched: single instance acquired");

        // --- Window ----------------------------------------------------
        var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(_mainWindow);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle);
        _mainWindow.Activate();
        BootLog.Info("OnLaunched: window activated");

        var appWindow = AppWindow.GetFromWindowId(windowId);

        // FB-12: DPI + work-area probe. Both size application paths below use
        // the window's actual DPI to convert DIP <-> physical pixels (same
        // conversion as the legacy SetWindowPos enforcement), and clamp the
        // FB-8 compact size to the monitor work area so the window always
        // fits on smaller / hi-DPI displays. See WindowSizing doc + tests.
        uint dpi = GetDpiForWindow(windowHandle);
        if (dpi == 0) dpi = 96; // pre-Win10-1607 or query failure: assume 100%
        int workWidthDip = CompactWidthDip;   // fallback when no work area is
        int workHeightDip = CompactHeightDip; // resolvable (behaves as before)
        try
        {
            var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
            if (displayArea?.WorkArea != null && displayArea.WorkArea.Width > 0 && displayArea.WorkArea.Height > 0)
            {
                workWidthDip = Math.Max(1, WindowSizing.PxToDip(displayArea.WorkArea.Width, dpi));
                workHeightDip = Math.Max(1, WindowSizing.PxToDip(displayArea.WorkArea.Height, dpi));
            }
        }
        catch (Exception ex)
        {
            BootLog.Info("OnLaunched: work-area probe FAILED (using compact fallback): " + ex);
        }
        (int fitW, int fitH) = WindowSizing.ComputeSizeDip(workWidthDip, workHeightDip);
        BootLog.Info($"OnLaunched: sizing workArea={workWidthDip}x{workHeightDip}dip @ {dpi}dpi -> window {fitW}x{fitH}dip");

        // --- FB-8: tray lifecycle state machine -------------------------
        // Every close/minimize/activate/exit transition flows through
        // TrayLifecycle (headless-testable decision logic); the methods
        // wired below are thin WinUI/Win32 shells. Decision rules and the
        // exit-ordering guarantee are pinned by
        // tests/CloudJump.App.Tests/TrayLifecycleTests.cs.
        _trayLifecycle = new TrayLifecycle(
            hideToTray: HideToTray,
            showFromTray: ShowWindowFromTray,
            disposeTrayIcon: DisposeTrayIcon,
            invokeShutdownSequence: InvokeShutdownSequence,
            showFirstMinimizeTip: ShowFirstMinimizeTip,
            log: BootLog.Info);

        // FB-8 §3.3: route the title bar minimize button to the tray instead
        // of minimizing to the taskbar (Win32 subclass intercept of
        // WM_SYSCOMMAND/SC_MINIMIZE on the main window HWND).
        _minimizeInterceptor = new MinimizeInterceptor(windowHandle, () => _trayLifecycle?.OnMinimizeRequested());

        if (appWindow != null)
        {
            try
            {
                appWindow.Title = "CloudJump";
                // FB-12: work-area-fitted default size in DIPs (was the fixed FB-8 960x560).
                appWindow.Resize(new Windows.Graphics.SizeInt32(fitW, fitH));
                BootLog.Info("OnLaunched: title+resize applied");
            }
            catch (Exception ex)
            {
                BootLog.Info("OnLaunched: title/resize FAILED: " + ex);
            }
        }

        // AppWindow.Resize is unreliable during OnLaunched in WinUI 3; enforce
        // the size once via Win32 as well (idempotent if Resize already worked).
        // FB-8 §3.6 / FB-12: scale the fitted DIP size by the window's actual
        // DPI instead of hardcoding physical pixels for a 150%-scaling
        // assumption. The DIP size (fitW/fitH) was already clamped to the
        // work area above using the SAME dpi value, so both paths agree.
        int physW = fitW * (int)dpi / 96;
        int physH = fitH * (int)dpi / 96;
        SetWindowPos(windowHandle, IntPtr.Zero, 0, 0, physW, physH,
            SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        BootLog.Info("OnLaunched: SetWindowPos(" + physW + "x" + physH + " @ " + dpi + "dpi) done");

        // FB-9 override (T6b): closing the window (X) hides it to the tray and
        // keeps the process alive; the tray Exit menu item is the ONLY real
        // exit path (it runs T6a's clean shutdown sequence).
        _mainWindow.AppWindow.Closing += OnWindowClosing;

        // --- Tray icon ---------------------------------------------------
        _tray = new TrayIcon();
        // Tray left/double-click or context-menu "Open" -> restore from tray.
        _tray.OpenRequested += RestoreFromTray;
        // Tray "Exit" -> dispose the icon, then run T6a's clean shutdown
        // sequence via the lifecycle guard (exactly-once).
        _tray.ExitRequested += () => _trayLifecycle?.OnExitRequested();

        if (!_tray.Register(_mainWindow))
        {
            BootLog.Info("OnLaunched: tray registration FAILED");
        }
        else
        {
            BootLog.Info("OnLaunched: tray registered");
        }
        BootLog.Info("OnLaunched: complete");
    }

    // --- FB-8: lifecycle entry points ------------------------------------

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // X button: minimize to tray instead of exiting (FB-9 override).
        args.Cancel = true;
        if (_trayLifecycle != null)
        {
            _trayLifecycle.OnCloseRequested();
        }
        else
        {
            sender.Hide(); // Defensive fallback; the lifecycle is always wired in practice.
        }
    }

    /// <summary>
    /// The single restore path shared by tray click, tray menu "Open", and
    /// second-instance relaunch (PROPOSAL-window-ux.md §3.4). When the window
    /// is hidden this routes through the lifecycle state machine; when it is
    /// already visible it just brings the window to the front (old behavior).
    /// </summary>
    private void RestoreFromTray()
    {
        if (_trayLifecycle != null && _trayLifecycle.State == TrayState.HiddenToTray)
        {
            _trayLifecycle.OnActivateRequested();
        }
        else
        {
            ShowWindowFromTray();
        }
    }

    // --- FB-8: lifecycle effects (thin WinUI/Win32 shells) ----------------

    private void HideToTray()
    {
        var window = _mainWindow;
        if (window == null) return;

        // Taskbar hiding (FB-8 "not the taskbar"): mark the window as a tool
        // window while hidden so no taskbar button (or Alt+Tab entry) lingers
        // for the hidden window. AppWindow.Hide() alone does not guarantee
        // taskbar-button removal (PROPOSAL-window-ux.md §3.2).
        SetExtendedStyle(WinRT.Interop.WindowNative.GetWindowHandle(window), addToolWindow: true);
        window.AppWindow.Hide();
        BootLog.Info("[tray] window hidden to tray (tool-window style set)");
    }

    private void ShowWindowFromTray()
    {
        var window = _mainWindow;
        if (window == null) return;

        // Clear the tool-window style BEFORE showing so the taskbar button returns.
        SetExtendedStyle(WinRT.Interop.WindowNative.GetWindowHandle(window), addToolWindow: false);
        window.AppWindow.Show();
        window.Activate();
        BootLog.Info("[tray] window restored from tray");
    }

    private void DisposeTrayIcon()
    {
        _tray?.Dispose();
        _tray = null;
    }

    private void InvokeShutdownSequence()
    {
        // Stop intercepting minimize messages before teardown begins.
        _minimizeInterceptor?.Dispose();

        // FB-9 seam (T6a): reuse MainWindow.ShutdownAsync — do NOT reimplement.
        // It is idempotent inside MainWindow (Interlocked guard), so the second
        // call coming from Window.Closed when the sequence terminates the app
        // is a harmless no-op (PROPOSAL-window-ux.md §4.2 re-entrancy note).
        var window = _mainWindow;
        if (window != null)
        {
            _ = window.ShutdownAsync();
        }
    }

    private void ShowFirstMinimizeTip()
    {
        // User decision (T6b): one-time balloon tip on the first minimize so
        // the user discovers that the tray Exit item is the only real exit.
        _tray?.ShowBalloonTip(
            "CloudJump",
            "Minimized to tray. Right-click the tray icon: Open to restore, Exit to quit.");
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        BootLog.Info("UNHANDLED: " + e.Exception);
        e.Handled = true; // keep the app alive in Phase 0
    }

    private void OnUnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
    {
        BootLog.Info("UNOBSERVED TASK EXCEPTION: " + e.Exception);
        e.SetObserved(); // mark as handled to prevent process crash
    }

    // --- FB-8: Win32 helpers ----------------------------------------------

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    /// <summary>
    /// Adds or clears WS_EX_TOOLWINDOW on a window's extended style. Tool
    /// windows do not appear in the taskbar or Alt+Tab — used to keep the
    /// hidden (tray-minimized) window out of the taskbar.
    /// </summary>
    private static void SetExtendedStyle(IntPtr hWnd, bool addToolWindow)
    {
        if (hWnd == IntPtr.Zero) return;
        IntPtr ex = GetWindowLongPtrW(hWnd, GWL_EXSTYLE);
        IntPtr updated = addToolWindow
            ? new IntPtr(ex.ToInt64() | WS_EX_TOOLWINDOW)
            : new IntPtr(ex.ToInt64() & ~WS_EX_TOOLWINDOW);
        if (updated != ex)
        {
            SetWindowLongPtrW(hWnd, GWL_EXSTYLE, updated);
        }
    }
}