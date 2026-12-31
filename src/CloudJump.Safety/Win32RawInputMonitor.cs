using System.Runtime.InteropServices;

namespace CloudJump.Safety;

/// <summary>
/// The production <see cref="IRawInputMonitor"/>: a pair of low-level hooks
/// (WH_KEYBOARD_LL + WH_MOUSE_LL) installed on a dedicated background thread that
/// runs its own message pump, because low-level hooks only receive events on the
/// thread that installed them (DESIGN.md §6.4).
/// </summary>
/// <remarks>
/// <para>
/// <b>Fail-closed.</b> If either hook fails to install, <see cref="TryStart"/>
/// returns <c>false</c> and the caller must treat the session as stopped rather
/// than run without its emergency brake.
/// </para>
/// <para>
/// The hooks <b>observe only</b> — every callback forwards to
/// <c>CallNextHookEx</c>, so nothing is swallowed and the machine keeps behaving
/// normally for the user. Handler exceptions are contained so a slow or broken
/// subscriber can never corrupt the input pipeline.
/// </para>
/// </remarks>
public sealed class Win32RawInputMonitor : IRawInputMonitor
{
    // ---- Hook ids -----------------------------------------------------------
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int HC_ACTION = 0;

    // ---- Keyboard messages --------------------------------------------------
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint WM_QUIT = 0x0012;

    // ---- Mouse messages -----------------------------------------------------
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;

    // Held for the lifetime of the hooks so the GC never collects the callback.
    private LowLevelKeyboardProc? _kbdProc;
    private LowLevelMouseProc? _mouseProc;

    private Thread? _thread;
    private IntPtr _kbdHook;
    private IntPtr _mouseHook;
    private uint _hookThreadId;
    private volatile bool _running;
    private string? _startError;
    private volatile bool _abort; // Set to abort hook installation (zombie-hook fix, P2-6)

    private readonly ManualResetEventSlim _idReady = new(false);
    private readonly ManualResetEventSlim _started = new(false);

    /// <inheritdoc/>
    public event Action<RawInputEvent>? InputObserved;

    /// <inheritdoc/>
    public bool IsActive => _running && _kbdHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;

    /// <inheritdoc/>
    public bool TryStart(out string? error)
    {
        error = null;
        if (_running)
        {
            error = "Raw-input monitor is already running.";
            return false;
        }

        _started.Reset();
        _idReady.Reset();
        _startError = null;

        _thread = new Thread(HookThread) { IsBackground = true, Name = "CloudJump.Safety.RawInput" };
        try { _thread.SetApartmentState(ApartmentState.STA); }
        catch (ThreadStateException) { /* STA is best-effort; LL hooks don't require it */ }
        _thread.Start();

        if (!_started.Wait(TimeSpan.FromSeconds(5)))
        {
            // Timeout: the thread may have started installing hooks but not finished.
            // Signal abort and run cleanup to ensure no zombie hooks are left installed.
            _abort = true;
            error = "Raw-input hook thread did not signal within 5 seconds.";
            Stop();
            return false;
        }
        if (_startError is not null)
        {
            error = _startError;
            return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public void Stop()
    {
        // Only post a quit if the hook thread actually captured its id.
        if (_idReady.IsSet && _hookThreadId != 0)
        {
            try { PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); }
            catch { /* best effort */ }
        }
        try { _thread?.Join(TimeSpan.FromSeconds(2)); }
        catch { /* ignore */ }
        Cleanup();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
        _kbdProc = null;
        _mouseProc = null;
        GC.SuppressFinalize(this);
    }

    // ---- Hook thread --------------------------------------------------------

    private void HookThread()
    {
        _hookThreadId = GetCurrentThreadId();
        _idReady.Set();

        // Check abort flag before doing any work (zombie-hook fix, P2-6).
        if (_abort) return;

        _kbdProc = KeyboardProc;
        _mouseProc = MouseProc;

        IntPtr module = GetModuleHandle(null);
        _kbdHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, module, 0);
        if (_kbdHook == IntPtr.Zero)
        {
            _startError = $"SetWindowsHookEx(WH_KEYBOARD_LL) failed (Win32 error {Marshal.GetLastWin32Error()}).";
            _started.Set();
            return;
        }

        // Check abort after keyboard hook is installed.
        if (_abort)
        {
            UnhookWindowsHookEx(_kbdHook);
            _kbdHook = IntPtr.Zero;
            _started.Set();
            return;
        }

        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            _startError = $"SetWindowsHookEx(WH_MOUSE_LL) failed (Win32 error {Marshal.GetLastWin32Error()}).";
            UnhookWindowsHookEx(_kbdHook);
            _kbdHook = IntPtr.Zero;
            _started.Set();
            return;
        }

        _running = true;
        _started.Set();

        // Message pump: required so the low-level hooks are delivered on this thread.
        // Check abort flag on each iteration to exit cleanly if the monitor was stopped
        // during hook setup (zombie-hook fix, P2-6).
        while (!_abort)
        {
            int ret = GetMessage(out MSG msg, IntPtr.Zero, 0, 0);
            if (ret <= 0) break; // WM_QUIT (0) or error (-1)
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        Cleanup();
    }

    private void Cleanup()
    {
        if (_kbdHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_kbdHook);
            _kbdHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _running = false;
    }

    // ---- Hook callbacks -----------------------------------------------------

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == HC_ACTION)
        {
            try
            {
                int message = wParam.ToInt32();
                RawInputKind? kind = message switch
                {
                    WM_KEYDOWN or WM_SYSKEYDOWN => RawInputKind.KeyDown,
                    WM_KEYUP or WM_SYSKEYUP => RawInputKind.KeyUp,
                    _ => null,
                };
                if (kind is { } k)
                {
                    KBDLLHOOKSTRUCT info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    Raise(new RawInputEvent(k, info.vkCode, info.dwExtraInfo, Environment.TickCount64));
                }
            }
            catch { /* a handler must never break the input pipeline */ }
        }
        return CallNextHookEx(_kbdHook, nCode, wParam, lParam);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == HC_ACTION)
        {
            try
            {
                int message = wParam.ToInt32();
                RawInputKind? kind = message switch
                {
                    WM_MOUSEMOVE => RawInputKind.MouseMove,
                    WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN => RawInputKind.MouseDown,
                    WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP or WM_XBUTTONUP => RawInputKind.MouseUp,
                    WM_MOUSEWHEEL => RawInputKind.Wheel,
                    _ => null,
                };
                if (kind is { } k)
                {
                    MSLLHOOKSTRUCT info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    Raise(new RawInputEvent(k, 0, info.dwExtraInfo, Environment.TickCount64));
                }
            }
            catch { /* a handler must never break the input pipeline */ }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void Raise(RawInputEvent e)
    {
        try { InputObserved?.Invoke(e); }
        catch { /* a slow/broken subscriber must not break the input pipeline */ }
    }

    // ---- P/Invoke -----------------------------------------------------------

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}