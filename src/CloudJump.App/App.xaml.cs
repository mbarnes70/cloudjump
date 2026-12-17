using System.IO.Pipes;
using System.Threading;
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
        var appWindow = AppWindow.GetFromWindowId(windowId);
        if (appWindow != null)
        {
            appWindow.Resize(new Windows.Graphics.SizeInt32(900, 600));
        }
        BootLog.Info("OnLaunched: window resized");
        _mainWindow.Activate();
        BootLog.Info("OnLaunched: window activated");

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
            _tray.Dispose();
            _tray = null;
            Exit();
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
}