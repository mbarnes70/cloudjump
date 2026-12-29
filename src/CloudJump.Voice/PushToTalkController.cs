using System.Runtime.InteropServices;

namespace CloudJump.Voice;

/// <summary>Keyboard event consumed by <see cref="PushToTalkController"/>.</summary>
public readonly record struct KeyEvent(uint VirtualKey, bool IsDown, long TimestampMs);

/// <summary>Source of raw keyboard events the controller listens to.</summary>
public interface IKeyboardEventSource
{
    /// <summary>Raised for every observed key down/up.</summary>
    event Action<KeyEvent>? KeyEventObserved;
}

/// <summary>
/// Push-to-talk state machine (DESIGN.md §6.5): the mic opens only while
/// **Ctrl+Space** is held. The controller is pure logic over key events — the
/// App binds <see cref="Held"/>/<see cref="Released"/> to microphone
/// open/close later; this library does not touch audio hardware.
/// </summary>
/// <remarks>
/// Semantics: "held" = both Ctrl and Space are down at the same instant,
/// regardless of press order (Space-first is natural when Ctrl is already
/// latched in another hotkey path). Releasing either key closes the mic.
/// </remarks>
public sealed class PushToTalkController : IDisposable
{
    public const uint VkControl = 0x11;
    public const uint VkSpace = 0x20;

    private readonly IKeyboardEventSource? _source;
    private readonly object _gate = new();
    private bool _ctrlDown;
    private bool _spaceDown;
    private bool _isActive;
    private bool _disposed;

    /// <summary>Creates a controller; when <paramref name="source"/> is given it subscribes automatically.</summary>
    public PushToTalkController(IKeyboardEventSource? source = null)
    {
        _source = source;
        if (_source is not null)
        {
            _source.KeyEventObserved += OnKeyEvent;
        }
    }

    /// <summary>Raised on the transition to "both keys held" — the App opens the mic here.</summary>
    public event Action? Held;

    /// <summary>Raised on any transition away from "both keys held" — the App closes the mic here.</summary>
    public event Action? Released;

    /// <summary>True while Ctrl+Space is held.</summary>
    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _isActive;
            }
        }
    }

    /// <summary>Feeds one key event (alternative to subscribing to a source).</summary>
    public void Observe(KeyEvent e) => OnKeyEvent(e);

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_source is not null)
            {
                _source.KeyEventObserved -= OnKeyEvent;
            }
        }

        GC.SuppressFinalize(this);
    }

    private void OnKeyEvent(KeyEvent e)
    {
        bool becameActive = false;
        bool becameInactive = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (e.VirtualKey == VkControl)
            {
                _ctrlDown = e.IsDown;
            }
            else if (e.VirtualKey == VkSpace)
            {
                _spaceDown = e.IsDown;
            }
            else
            {
                return;
            }

            bool bothHeld = _ctrlDown && _spaceDown;
            if (bothHeld && !_isActive)
            {
                _isActive = true;
                becameActive = true;
            }
            else if (!bothHeld && _isActive)
            {
                _isActive = false;
                becameInactive = true;
            }
        }

        // Events raised outside the lock so subscribers can call back safely.
        try
        {
            if (becameActive)
            {
                Held?.Invoke();
            }
            else if (becameInactive)
            {
                Released?.Invoke();
            }
        }
        catch
        {
            // a slow/broken subscriber must never break the key pipeline
        }
    }
}

/// <summary>
/// The production <see cref="IKeyboardEventSource"/>: a low-level keyboard hook
/// (WH_KEYBOARD_LL) on a dedicated thread with its own message pump — the same
/// proven pattern as CloudJump.Safety's raw input monitor. The hook observes
/// only: every callback forwards via <c>CallNextHookEx</c>, so Ctrl+Space keeps
/// reaching the foreground application unchanged.
/// </summary>
/// <remarks>
/// CJ-PTT-FIX: The constructor only subscribes to events; the caller MUST
/// call <see cref="TryStart"/> to actually install the hook thread. Without
/// <see cref="TryStart"/>, the hotkey is silently dead.
/// </remarks>
public sealed class Win32KeyboardEventSource : IKeyboardEventSource, IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int HC_ACTION = 0;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint WM_QUIT = 0x0012;

    private LowLevelKeyboardProc? _proc;
    private Thread? _thread;
    private IntPtr _hook;
    private uint _hookThreadId;
    private volatile bool _running;
    private string? _startError;

    private readonly ManualResetEventSlim _idReady = new(false);
    private readonly ManualResetEventSlim _started = new(false);

    /// <inheritdoc/>
    public event Action<KeyEvent>? KeyEventObserved;

    /// <summary>True while the hook thread is pumping.</summary>
    public bool IsActive => _running;

    /// <summary>Installs the hook. Returns false with a reason when it fails.</summary>
    public bool TryStart(out string? error)
    {
        error = null;
        if (_running)
        {
            error = "Keyboard event source is already running.";
            return false;
        }

        _started.Reset();
        _idReady.Reset();
        _startError = null;

        _thread = new Thread(HookThread) { IsBackground = true, Name = "CloudJump.Voice.KeyboardHook" };
        _thread.Start();

        if (!_started.Wait(TimeSpan.FromSeconds(5)))
        {
            error = "Keyboard hook thread did not signal within 5 seconds.";
            return false;
        }

        if (_startError is not null)
        {
            error = _startError;
            return false;
        }

        return true;
    }

    /// <summary>Removes the hook and stops the pump thread.</summary>
    public void Stop()
    {
        if (_idReady.IsSet && _hookThreadId != 0)
        {
            try { PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); }
            catch { /* best effort */ }
        }

        try { _thread?.Join(TimeSpan.FromSeconds(2)); }
        catch { /* ignore */ }

        _running = false;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
        _proc = null;
        GC.SuppressFinalize(this);
    }

    private void HookThread()
    {
        _hookThreadId = GetCurrentThreadId();
        _idReady.Set();

        _proc = KeyboardProc;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
        {
            _startError = $"SetWindowsHookEx(WH_KEYBOARD_LL) failed (Win32 error {Marshal.GetLastWin32Error()}).";
            _started.Set();
            return;
        }

        _running = true;
        _started.Set();

        while (true)
        {
            int ret = GetMessage(out _, IntPtr.Zero, 0, 0);
            if (ret <= 0)
            {
                break;
            }
        }

        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        _running = false;
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == HC_ACTION)
        {
            try
            {
                int message = wParam.ToInt32();
                bool? isDown = message switch
                {
                    WM_KEYDOWN or WM_SYSKEYDOWN => true,
                    WM_KEYUP or WM_SYSKEYUP => false,
                    _ => null,
                };
                if (isDown is { } down)
                {
                    var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    KeyEventObserved?.Invoke(new KeyEvent(info.vkCode, down, Environment.TickCount64));
                }
            }
            catch
            {
                // a handler must never break the key pipeline
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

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

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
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
}
