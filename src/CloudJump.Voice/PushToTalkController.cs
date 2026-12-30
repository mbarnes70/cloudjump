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
/// Push-to-talk state machine (DESIGN.md §6.5): the mic opens only while the
/// configured hotkey combination (default **Ctrl+Space**) is held. The
/// controller is pure logic over key events — the App binds
/// <see cref="Held"/>/<see cref="Released"/> to microphone open/close later;
/// this library does not touch audio hardware.
/// </summary>
/// <remarks>
/// Semantics: "held" = the primary key AND every required modifier are down
/// at the same instant, regardless of press order (Space-first is natural
/// when Ctrl is already latched in another hotkey path). Releasing any combo
/// key closes the mic. RM-0.2.0: the combination comes from the
/// <c>VoiceSettings.PttHotkey</c> setting via <see cref="PttHotkeyCombo"/>;
/// the parameterless constructor keeps the documented Ctrl+Space default.
/// </remarks>
public sealed class PushToTalkController : IDisposable
{
    public const uint VkControl = 0x11;
    public const uint VkSpace = 0x20;

    private readonly PttHotkeyCombo _combo;
    private readonly (uint Vk, string Name)[] _watchedKeys;
    private readonly Dictionary<uint, bool> _down = new();
    private readonly HashSet<uint> _loggedFirstDown = new();
    private readonly HashSet<uint> _loggedFirstUp = new();
    private readonly IKeyboardEventSource? _source;
    private readonly object _gate = new();
    private bool _isActive;
    private bool _disposed;

    /// <summary>
    /// Creates a controller; when <paramref name="source"/> is given it
    /// subscribes automatically. <paramref name="combo"/> selects the
    /// hotkey combination; omit it for the default Ctrl+Space.
    /// </summary>
    public PushToTalkController(IKeyboardEventSource? source = null, PttHotkeyCombo? combo = null)
    {
        _combo = combo ?? PttHotkeyCombo.Default;
        _watchedKeys = _combo.WatchedKeys();
        _source = source;
        if (_source is not null)
        {
            _source.KeyEventObserved += OnKeyEvent;
        }
    }

    /// <summary>The parsed hotkey combination this controller reacts to.</summary>
    public PttHotkeyCombo Combo => _combo;

    /// <summary>Raised on the transition to "hotkey held" — the App opens the mic here.</summary>
    public event Action? Held;

    /// <summary>Raised on any transition away from "hotkey held" — the App closes the mic here.</summary>
    public event Action? Released;

    /// <summary>
    /// Raised for diagnostic events. Consumers (App) should wire this to BootLog
    /// for PTT lifecycle visibility when diagnostics are enabled.
    /// </summary>
    public event Action<string>? Log;

    /// <summary>True while the hotkey combination is held.</summary>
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
        bool wasActive = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            wasActive = _isActive;
            if (_source is not null)
            {
                _source.KeyEventObserved -= OnKeyEvent;
            }
        }

        Log?.Invoke($"PushToTalkController disposed (wasActive={wasActive}, hotkey={_combo.Description})");
        GC.SuppressFinalize(this);
    }

    private void OnKeyEvent(KeyEvent e)
    {
        string? firstEventLog = null;
        string? transitionLog = null;
        bool becameActive = false;
        bool becameInactive = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            bool isWatched = false;
            foreach (var (vk, _) in _watchedKeys)
            {
                if (vk == e.VirtualKey)
                {
                    isWatched = true;
                    break;
                }
            }
            if (!isWatched)
            {
                return;
            }

            _down[e.VirtualKey] = e.IsDown;

            // CJ-PTT-DIAG: one-time lines so a boot.log can tell "the hook
            // delivers keyboard events" apart from "no events at all" — the
            // exact ambiguity that made the user's Ctrl+Space feel "dead".
            // One line per watched key (primary key keeps the original
            // "hook is delivering" phrasing; modifiers log plainly).
            foreach (var (vk, name) in _watchedKeys)
            {
                if (vk != e.VirtualKey)
                {
                    continue;
                }
                if (e.IsDown && !_loggedFirstDown.Contains(vk))
                {
                    _loggedFirstDown.Add(vk);
                    firstEventLog = vk == _combo.PrimaryVk
                        ? $"PTT: first {name} down observed — hook is delivering keyboard events."
                        : $"PTT: first {name} down observed.";
                }
                else if (!e.IsDown && !_loggedFirstUp.Contains(vk))
                {
                    _loggedFirstUp.Add(vk);
                    firstEventLog = $"PTT: first {name} up observed.";
                }
            }

            bool allHeld = AreAllComboKeysHeld();
            if (allHeld && !_isActive)
            {
                _isActive = true;
                becameActive = true;
                transitionLog = $"PTT: {_combo.Description} held — mic open.";
            }
            else if (!allHeld && _isActive)
            {
                _isActive = false;
                becameInactive = true;
                transitionLog = $"PTT: {_combo.Description} released — mic closed.";
            }
        }

        if (firstEventLog is not null)
        {
            Log?.Invoke(firstEventLog);
        }

        if (transitionLog is not null)
        {
            Log?.Invoke(transitionLog);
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

    private bool AreAllComboKeysHeld()
    {
        foreach (var (vk, _) in _watchedKeys)
        {
            if (!_down.TryGetValue(vk, out var isDown) || !isDown)
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// The production <see cref="IKeyboardEventSource"/>: a low-level keyboard hook
/// (WH_KEYBOARD_LL) on a dedicated thread with its own message pump — the same
/// proven pattern as CloudJump.Safety's raw input monitor. The hook observes
/// only: every callback forwards via <c>CallNextHookEx</c>, so the push-to-talk
/// combination keeps reaching the foreground application unchanged.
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

    /// <summary>
    /// Raised for hook lifecycle diagnostics (registered / failed / removed /
    /// died). The App wires this to BootLog so a user can tell from
    /// boot.log why the push-to-talk hotkey did nothing.
    /// </summary>
    public event Action<string>? Log;

    private bool _loggedProcError;

    /// <summary>True while the hook thread is pumping.</summary>
    public bool IsActive => _running;

    /// <summary>Installs the hook. Returns false with a reason when it fails.</summary>
    public bool TryStart(out string? error)
    {
        error = null;
        if (_running)
        {
            error = "Keyboard event source is already running.";
            Log?.Invoke("PTT: keyboard hook start refused — already running.");
            return false;
        }

        _started.Reset();
        _idReady.Reset();
        _startError = null;
        _loggedProcError = false;

        _thread = new Thread(HookThread) { IsBackground = true, Name = "CloudJump.Voice.KeyboardHook" };
        _thread.Start();

        if (!_started.Wait(TimeSpan.FromSeconds(5)))
        {
            error = "Keyboard hook thread did not signal within 5 seconds.";
            Log?.Invoke($"PTT: keyboard hook start failed: {error}");
            return false;
        }

        if (_startError is not null)
        {
            error = _startError;
            Log?.Invoke($"PTT: keyboard hook start failed: {error}");
            return false;
        }

        Log?.Invoke("PTT: keyboard hook registered (WH_KEYBOARD_LL) — push-to-talk is live.");
        return true;
    }

    /// <summary>Removes the hook and stops the pump thread.</summary>
    public void Stop()
    {
        if (_thread is null)
        {
            return;
        }

        Log?.Invoke("PTT: keyboard hook stop requested.");
        if (_idReady.IsSet && _hookThreadId != 0)
        {
            try
            {
                if (!PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero))
                {
                    Log?.Invoke($"PTT: could not post WM_QUIT to hook thread (Win32 error {Marshal.GetLastWin32Error()}); waiting out the join timeout.");
                }
            }
            catch { /* best effort */ }
        }

        if (_thread.Join(TimeSpan.FromSeconds(2)))
        {
            Log?.Invoke("PTT: keyboard hook removed and hook thread exited.");
        }
        else
        {
            // CJ-PTT-DIAG: the "hook died" case the user cannot see today —
            // surface it instead of letting it die silently.
            Log?.Invoke("PTT: WARNING — hook thread did not exit within 2 s of Stop(); the push-to-talk hotkey may be dead until the app restarts.");
        }

        _running = false;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
        // CJ-PTT-ROBUST: keep _proc alive for the object's lifetime. The
        // OS-held native hook retains only the marshaled delegate's thunk
        // address; clearing _proc here could let GC reclaim the delegate
        // while a surviving hook thread still calls it (Stop() can time out
        // in the Join), which would crash the process on the next keystroke.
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

        int exitReason = 0;
        while (true)
        {
            int ret = GetMessage(out _, IntPtr.Zero, 0, 0);
            if (ret == -1)
            {
                exitReason = -1; // GetMessage error — hook died abnormally
                break;
            }
            if (ret == 0)
            {
                exitReason = 0; // WM_QUIT — clean shutdown
                break;
            }
        }

        if (_hook != IntPtr.Zero)
        {
            if (!UnhookWindowsHookEx(_hook))
            {
                Log?.Invoke($"PTT: WARNING — UnhookWindowsHookEx failed (Win32 error {Marshal.GetLastWin32Error()}); hook may remain installed.");
            }
            _hook = IntPtr.Zero;
        }

        _running = false;

        // Log the exit from the thread itself: this is the "hook died / removed"
        // line. GetMessage ret == -1 is the abnormal death (e.g. the thread
        // was killed by a message-queue failure); 0 is a clean Stop().
        if (exitReason != 0)
        {
            Log?.Invoke($"PTT: keyboard hook thread exited abnormally (GetMessage error, Win32 {Marshal.GetLastWin32Error()}) — push-to-talk is now dead until the app restarts.");
        }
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
            catch (Exception ex)
            {
                // A broken subscriber must never break the key pipeline — but
                // die loud, not silent: log the first exception so boot.log
                // explains a PTT that registers but never engages.
                if (!_loggedProcError)
                {
                    _loggedProcError = true;
                    Log?.Invoke($"PTT: WARNING — exception in keyboard hook callback ({ex.GetType().Name}: {ex.Message}); events will keep flowing but the first PTT engagement may be lost.");
                }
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

    [DllImport("user32.dll", SetLastError = true)]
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
