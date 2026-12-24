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

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        BootLog.Info("OnLaunched: start");

        // --- Single-instance guard -------------------------------------
        _singleInstance = new SingleInstanceGuard();
        _mainWindow = new MainWindow();
        BootLog.Info("OnLaunched: MainWindow created");

        if (!_singleInstance.TryAcquire(_mainWindow))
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
        if (appWindow != null)
        {
            try
            {
                appWindow.Title = "CloudJump";
                // Use 1200 effective pixels width to accommodate settings row at all DPI scalings
                appWindow.Resize(new Windows.Graphics.SizeInt32(1200, 600));
                BootLog.Info("OnLaunched: title+resize applied");
            }
            catch (Exception ex)
            {
                BootLog.Info("OnLaunched: title/resize FAILED: " + ex);
            }
        }

        // AppWindow.Resize is unreliable during OnLaunched in WinUI 3; enforce
        // the size once via Win32 as well (idempotent if Resize already worked).
        // Use physical pixels: at 150% scaling, 1200 DIPs = 1800 physical pixels.
        // We use 1800 to handle 150% scaling; 1200 DIPs should be visible.
        SetWindowPos(windowHandle, IntPtr.Zero, 0, 0, 1800, 600,
            SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        BootLog.Info("OnLaunched: SetWindowPos(1800x600) done");

        // Closing the window hides it to the tray instead of exiting.
        _mainWindow.AppWindow.Closing += OnWindowClosing;

        // --- Tray icon ---------------------------------------------------
        _tray = new TrayIcon();
        _tray.OpenRequested += () =>
        {
            _mainWindow.AppWindow.Show();
            _mainWindow.Activate();
        };
        _tray.ExitRequested += () =>
        {
            _tray?.Dispose();
            _tray = null;
            // FB-9: Run the clean shutdown sequence (cancels background loops,
            // kills whisper child process, disposes components, then exits).
            _mainWindow?.ShutdownAsync();
        };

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

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Minimize to tray instead of exiting.
        args.Cancel = true;
        sender.Hide();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        BootLog.Info("UNHANDLED: " + e.Exception);
        e.Handled = true; // keep the app alive in Phase 0
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
}