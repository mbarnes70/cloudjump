namespace CloudJump.Input;

/// <summary>Mouse button identifiers used by the hold ledger.</summary>
public enum MouseButton
{
    Left = 0,
    Right = 1,
    Middle = 2
}

/// <summary>
/// A fully-specified synthetic input record, ready for SendInput.
/// Kept as data so fakes can inspect the exact records a service would send.
/// </summary>
public sealed record class SyntheticInputRecord
{
    /// <summary>true = key down / button down; false = key up / button up.</summary>
    public required bool IsDown { get; init; }

    /// <summary>VK code for keyboard records; ignored for mouse records.</summary>
    public uint Vk { get; init; }

    /// <summary>0 = keyboard record, 1 = mouse record.</summary>
    public required byte IsMouse { get; init; }

    /// <summary>MouseButton when <see cref="IsMouse"/> is 1.</summary>
    public MouseButton Button { get; init; }

    /// <summary>True when this record holds a key down (down-only, no paired up yet).</summary>
    public bool Hold { get; init; }
}

/// <summary>Outcome of a SendInputs call.</summary>
public sealed record SendInputsResult(int Sent, int Requested)
{
    public bool AllSent => Sent == Requested;

    public static SendInputsResult Truncated(int requested) => new(0, requested);
}

/// <summary>VkKeyScanEx result for one character on the active layout.</summary>
public readonly struct KeyScanResult
{
    /// <summary>Raw value; 0xFFFF means the character has no key on this layout.</summary>
    public ushort Value { get; }

    public bool Success => Value != 0xFFFF;

    public uint VirtualKey => (uint)(Value & 0xFF);

    public bool NeedsShift => (Value & 0x100) != 0;

    public KeyScanResult(ushort value) => Value = value;

    public static KeyScanResult Failure => new(0xFFFF);
}

/// <summary>
/// The Win32 seam. EVERY call into Win32 in this project goes through this
/// interface so tests run headless with <see cref="FakeInputSink"/>
/// (same split as CloudJump.Uia's FakeUIAutomationAdapter).
/// </summary>
public interface IInputSink
{
    /// <summary>
    /// Send a batch of synthetic records via SendInput. Every record's
    /// dwExtraInfo must be set to <paramref name="dwExtraInfo"/> so our
    /// events are distinguishable from the user's.
    /// </summary>
    SendInputsResult SendInputs(IReadOnlyList<SyntheticInputRecord> records, uint dwExtraInfo);

    /// <summary>
    /// Send a batch of coordinate-based records (mouse move, button, wheel)
    /// via SendInput with MOUSEEVENTF_ABSOLUTE. Every record's dwExtraInfo
    /// must be set to <paramref name="dwExtraInfo"/> so our events are
    /// distinguishable from the user's.
    /// </summary>
    SendInputsResult SendInputs(IReadOnlyList<CoordinateInputRecord> records, uint dwExtraInfo);

    /// <summary>
    /// True when any of Shift/Ctrl/Alt/Win is currently held by the user
    /// (GetAsyncKeyState on all eight keys). Drive actions must refuse to
    /// start when this is true.
    /// </summary>
    bool AreGuardedModifiersDown();

    /// <summary>
    /// VkKeyScanExW for one character on the foreground keyboard layout.
    /// Use for punctuation and any non-alphanumeric character.
    /// </summary>
    KeyScanResult ScanKey(char c);

    /// <summary>
    /// WindowFromPoint check: true when the window at the given screen point
    /// is the target's own window (ownership verified, never another app).
    /// </summary>
    bool VerifyWindowOwnership(IntPtr targetWindow, int x, int y);

    /// <summary>True when the target window belongs to an elevated process (we cannot deliver over it).</summary>
    bool IsElevatedWindow(IntPtr hwnd);

    /// <summary>
    /// Post a key down/up to the target's own window (background fallback).
    /// keyUp=false posts WM_KEYDOWN, true posts WM_KEYUP.
    /// </summary>
    bool PostKeyToWindow(IntPtr hwnd, uint vk, bool keyUp);

    /// <summary>Post a key-down-then-up pair via WM_KEYDOWN/WM_KEYUP to the window.</summary>
    bool PostKeyPair(IntPtr hwnd, uint vk);

    /// <summary>
    /// Post a mouse click (down+up at client coords) to the target's own
    /// window — no pointer move (WPARAM carries the coordinates).
    /// </summary>
    bool PostMouseClick(IntPtr hwnd, int x, int y, MouseButton button);

    /// <summary>Post a mouse-button down-or-up event to the window (hold tracking).</summary>
    bool PostMouseToWindow(IntPtr hwnd, int x, int y, MouseButton button, bool isDown);

    /// <summary>
    /// CJ-P1-7: post a mouse click at a SCREEN point by resolving the actual
    /// child window under that point (WindowFromPoint), verifying it belongs
    /// to the target's root window, converting to the child's CLIENT
    /// coordinates (ScreenToClient — WM_LBUTTONDOWN lParam must be client
    /// coordinates), and posting down+up to that child. Returns false when
    /// the point resolves outside the target's root window.
    /// </summary>
    bool PostMouseClickAtScreenPoint(IntPtr targetWindow, int screenX, int screenY, MouseButton button);

    /// <summary>The system's foreground window (window-ownership check for drive mode).</summary>
    IntPtr GetForegroundWindow();
}
