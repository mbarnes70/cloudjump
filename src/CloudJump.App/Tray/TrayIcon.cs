using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace CloudJump.App.Tray;

/// <summary>
/// Win32 shell notify icon (Shell_NotifyIcon) wrapped as a managed helper.
/// No third-party NuGet; native P/Invoke only.
///
/// Callback design (Phase 0): Shell_NotifyIcon delivers notifications as a
/// window message to the HWND given in NOTIFYICONDATA. WinUI 3 windows do not
/// expose their WndProc, so we create a hidden message-only window (HWND_MESSAGE)
/// whose WndProc we own via SetWindowLongPtr, and register THAT as the callback
/// target. Left-click / tray-select raises OpenRequested; right-click shows a
/// small native context menu (Open / Exit).
/// </summary>
internal static class Shell32
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern bool Shell_NotifyIcon(NimAddDeleteModify dwMessage, ref NotifyIconData pnid);
}

[Flags]
public enum NotifyIconFlags : uint
{
    NIF_MESSAGE = 0x00000001,
    NIF_ICON = 0x00000002,
    NIF_TIP = 0x00000004,
    NIF_STATE = 0x00000008,
    NIF_INFO = 0x00000010,
}

public enum NimAddDeleteModify : uint
{
    NIM_ADD = 0x00000000,
    NIM_MODIFY = 0x00000001,
    NIM_DELETE = 0x00000002,
    NIM_SETVERSION = 0x00000004,
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct NotifyIconData
{
    public uint cbSize;
    public IntPtr hWnd;
    public uint uID;
    public NotifyIconFlags uFlags;
    public uint uCallbackMessage;
    public IntPtr hIcon;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string szTip;

    public uint dwState;
    public uint dwStateMask;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
    public string szInfo;

    public uint uTimeout; // union with uVersion

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
    public string szInfoTitle;

    public uint dwInfoFlags;
    public Guid guidItem;
    public IntPtr hBalloonIcon;
}

/// <summary>
/// Tray icon backed by Win32 Shell_NotifyIcon P/Invoke.
/// </summary>
public class TrayIcon : IDisposable
{
    private const int TrayCallbackMessageId = 0x8000 + 42; // WM_APP-range private message

    private IntPtr _callbackHwnd;      // hidden message-only window
    private IntPtr _prevWndProc;
    private WndProcDelegate? _wndProcDelegate; // keep delegate alive (GC)
    private uint _iconId = 1;
    private bool _disposed;
    private IntPtr _hIcon;
    private bool _ownsIcon;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Registers the tray icon. Creates a hidden message-only window to receive
    /// Shell_NotifyIcon callbacks. Returns true on success.
    /// </summary>
    public bool Register(Window window)
    {
        if (_disposed) return false;

        IntPtr windowHandle = WindowNative.GetWindowHandle(window);
        if (windowHandle == IntPtr.Zero)
        {
            System.Diagnostics.Debug.WriteLine("[CloudJump.Tray] Window handle is zero.");
            return false;
        }

        BootLog.Info("Tray: creating callback window");
        if (!CreateCallbackWindow())
        {
            BootLog.Info("Tray: callback window FAILED");
            return false;
        }
        BootLog.Info("Tray: callback window created");

        _hIcon = LoadTrayIcon(out bool ownsIcon);
        _ownsIcon = _hIcon != IntPtr.Zero && ownsIcon;

        var nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _callbackHwnd,
            uID = _iconId,
            uFlags = NotifyIconFlags.NIF_MESSAGE | NotifyIconFlags.NIF_ICON | NotifyIconFlags.NIF_TIP,
            uCallbackMessage = (uint)TrayCallbackMessageId,
            hIcon = _hIcon,
            // FB-8: explicit tooltip (user decision); em dash via unicode escape
            // keeps this source file pure ASCII.
            szTip = "CloudJump \u2014 running",
        };

        BootLog.Info("Tray: calling Shell_NotifyIcon NIM_ADD");
        bool result = Shell32.Shell_NotifyIcon(NimAddDeleteModify.NIM_ADD, ref nid);
        BootLog.Info("Tray: NIM_ADD result=" + result);
        if (!result)
        {
            return false;
        }

        System.Diagnostics.Debug.WriteLine("[CloudJump.Tray] Tray icon registered (callback HWND " + _callbackHwnd + ").");
        return true;
    }

    // Pure Win32 icon loading (no System.Drawing dependency).
    private const uint IMAGE_ICON = 1;
    private const uint LR_DEFAULTSIZE = 0x00000040;
    private const uint LR_SHARED = 0x00008000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(string szFileName, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>
    /// FB-13: hardened icon loading chain. Order:
    ///   1. ExtractIconEx on the running exe (the ApplicationIcon resource
    ///      embedded via &lt;ApplicationIcon&gt; in the csproj) - the real icon.
    ///   2. LoadImage on the module's embedded icon resource ("#1" = first
    ///      icon group; the .NET SDK names the ApplicationIcon resource #1).
    ///   3. SystemIcons.Application - shared, so the caller must NOT destroy
    ///      it (returned via <paramref name="ownsIcon"/> = false).
    /// Never returns IntPtr.Zero while a usable icon exists.
    /// </summary>
    internal static IntPtr LoadTrayIcon(out bool ownsIcon)
    {
        ownsIcon = false;

        // 1) The exe's embedded icon resource.
        try
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                var large = new IntPtr[1];
                uint extracted = ExtractIconEx(path, 0, large, null, 1);
                if (extracted > 0 && large[0] != IntPtr.Zero)
                {
                    ownsIcon = true;
                    return large[0];
                }
            }
        }
        catch
        {
            // fall through to embedded-resource fallback
        }

        // 2) Embedded icon resource in the running module, by ordinal id 1
        //    (the SDK emits the ApplicationIcon as the first icon group).
        try
        {
            IntPtr hInst = GetModuleHandle(null);
            if (hInst != IntPtr.Zero)
            {
                IntPtr embedded = LoadImage(hInst, "#1", IMAGE_ICON, 32, 32, LR_SHARED | LR_DEFAULTSIZE);
                if (embedded != IntPtr.Zero)
                {
                    // LR_SHARED: the icon must not be destroyed by the caller.
                    ownsIcon = false;
                    return embedded;
                }
            }
        }
        catch
        {
            // fall through to the system icon
        }

        // 3) Last resort: the OS application icon. Shared handle; never
        //    destroy it. SystemIcons.Application is a usable, non-zero icon
        //    on every supported Windows version, so the chain only returns
        //    Zero in the (unsupported) case where even this is unavailable.
        try
        {
            IntPtr sys = System.Drawing.SystemIcons.Application.Handle;
            if (sys != IntPtr.Zero)
            {
                ownsIcon = false;
                return sys;
            }
        }
        catch
        {
            // No system icon available either; return Zero.
        }

        return IntPtr.Zero;
    }

    private const int GWLP_WNDPROC = -4;
    private const int HWND_MESSAGE = -3;
    private const uint WS_POPUP = 0x80000000;
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    private delegate IntPtr DefWindowProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly DefWindowProcDelegate s_defWindowProc = DefWindowProcW;
    private static readonly IntPtr s_defWindowProcPtr = Marshal.GetFunctionPointerForDelegate(s_defWindowProc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static IntPtr _classAtom = IntPtr.Zero;
    private static readonly string WindowClassName = "CloudJumpTrayCallbackWindow";

    private bool CreateCallbackWindow()
    {
        IntPtr hInstance = GetModuleHandle(null);

        // Register a simple window class once (message-only windows still need a class).
        if (_classAtom == IntPtr.Zero)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = s_defWindowProcPtr,
                hInstance = hInstance,
                lpszClassName = WindowClassName,
            };
            _classAtom = RegisterClassExW(ref wc);
            if (_classAtom == IntPtr.Zero) return false;
        }

        _callbackHwnd = CreateWindowExW(
            0, WindowClassName, null, WS_POPUP,
            0, 0, 0, 0,
            new IntPtr(HWND_MESSAGE), IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_callbackHwnd == IntPtr.Zero) return false;

        _wndProcDelegate = OnTrayMessage;
        _prevWndProc = SetWindowLongPtrW(_callbackHwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
        return true;
    }

    private IntPtr OnTrayMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == (uint)TrayCallbackMessageId)
        {
            // lParam carries the icon event.
            int iconEvent = lParam.ToInt32();
            switch (iconEvent)
            {
                case TrayEventConstants.WM_LBUTTONUP:
                case TrayEventConstants.WM_LBUTTONDBLCLK:
                    OpenRequested?.Invoke();
                    return IntPtr.Zero;
                case TrayEventConstants.WM_RBUTTONUP:
                    ShowContextMenu();
                    return IntPtr.Zero;
            }
        }
        return CallWindowProcW(_prevWndProc, hWnd, msg, wParam, lParam);
    }

    private static class TrayEventConstants
    {
        public const int WM_LBUTTONUP = 0x0202;
        public const int WM_LBUTTONDBLCLK = 0x0203;
        public const int WM_RBUTTONUP = 0x0205;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterClassExW(ref WNDCLASSEXW lpwcx);

    // ---- Context menu ----------------------------------------------------

    private void ShowContextMenu()
    {
        IntPtr hMenu = Win32Menu.CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            System.Diagnostics.Debug.WriteLine("[CloudJump.Tray] Failed to create popup menu.");
            return;
        }

        Win32Menu.AppendMenu(hMenu, Win32Menu.MF_STRING, (uint)Win32MenuItem.Open, "Open");
        Win32Menu.AppendMenu(hMenu, Win32Menu.MF_SEPARATOR, 0, string.Empty);
        Win32Menu.AppendMenu(hMenu, Win32Menu.MF_STRING, (uint)Win32MenuItem.Exit, "Exit");

        Win32Menu.GetCursorPos(out var point);
        uint flags = Win32Menu.TPM_RIGHTBUTTON | Win32Menu.TPM_LEFTALIGN | Win32Menu.TPM_BOTTOMALIGN | Win32Menu.TPM_RETURNCMD;
        int cmd = Win32Menu.TrackPopupMenuEx(hMenu, flags, point.X, point.Y, _callbackHwnd, IntPtr.Zero);

        Win32Menu.PostMessage(_callbackHwnd, Win32Menu.WM_NULL, IntPtr.Zero, IntPtr.Zero);
        Win32Menu.DestroyMenu(hMenu);

        switch ((Win32MenuItem)cmd)
        {
            case Win32MenuItem.Open:
                OpenRequested?.Invoke();
                break;
            case Win32MenuItem.Exit:
                ExitRequested?.Invoke();
                break;
        }
    }

    // ---- FB-8: Balloon tip -----------------------------------------------

    private const uint NIIF_INFO = 0x00000001;

    /// <summary>
    /// FB-8: Shows a balloon tip over the tray icon (NIM_MODIFY + NIF_INFO).
    /// Used for the one-time "minimized to tray" hint so the user discovers
    /// that the tray Exit item is the only real exit path. No-op when not
    /// registered or already disposed. Inputs are truncated to the
    /// NOTIFYICONDATA buffer limits (message 255, title 63 chars).
    /// </summary>
    public void ShowBalloonTip(string title, string message)
    {
        if (_disposed || _callbackHwnd == IntPtr.Zero) return;

        if (message.Length > 255) message = message.Substring(0, 255);
        if (title.Length > 63) title = title.Substring(0, 63);

        var nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _callbackHwnd,
            uID = _iconId,
            uFlags = NotifyIconFlags.NIF_INFO,
            szInfo = message,
            szInfoTitle = title,
            uTimeout = 5000,
            dwInfoFlags = NIIF_INFO,
        };
        Shell32.Shell_NotifyIcon(NimAddDeleteModify.NIM_MODIFY, ref nid);
        System.Diagnostics.Debug.WriteLine("[CloudJump.Tray] balloon tip shown: " + title);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_callbackHwnd != IntPtr.Zero)
        {
            var nid = new NotifyIconData
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                hWnd = _callbackHwnd,
                uID = _iconId,
            };
            Shell32.Shell_NotifyIcon(NimAddDeleteModify.NIM_DELETE, ref nid);
            DestroyWindow(_callbackHwnd);
            _callbackHwnd = IntPtr.Zero;
        }

        if (_hIcon != IntPtr.Zero && _ownsIcon)
        {
            DestroyIcon(_hIcon);
        }
        _hIcon = IntPtr.Zero;
        _wndProcDelegate = null;
    }
}

internal enum Win32MenuItem
{
    Open = 40001,
    Exit = 40002,
}

internal static class Win32Menu
{
    public const uint MF_STRING = 0x00000000;
    public const uint MF_SEPARATOR = 0x00000800;
    public const uint TPM_LEFTALIGN = 0x00000000;
    public const uint TPM_BOTTOMALIGN = 0x00000020;
    public const uint TPM_RIGHTBUTTON = 0x00000002;
    public const uint TPM_RETURNCMD = 0x00000100;
    public const int WM_NULL = 0x0000;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    public static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);
}