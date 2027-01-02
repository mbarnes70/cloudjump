using CloudJump.Uia;

namespace CloudJump.Input;

/// <summary>
/// How input is delivered. DESIGN.md §6.3: Background is the preferred path
/// (pointer never moves); Drive is explicit opt-in and moves real input.
/// </summary>
public enum InputMode
{
    /// <summary>UIA patterns first; raw post to the target's own window as fallback. Pointer never moves.</summary>
    Background,

    /// <summary>Real input via SendInput; every record tagged with dwExtraInfo.</summary>
    Drive
}

/// <summary>
/// What the caller wants done. Kinds map to the UIA patterns named in
/// DESIGN.md §6.3 plus raw key/press actions.
/// </summary>
public enum InputActionKind
{
    /// <summary>Click/activate the element (InvokePattern).</summary>
    Invoke,

    /// <summary>Toggle the element on/off (TogglePattern).</summary>
    Toggle,

    /// <summary>Select the item (SelectionItemPattern).</summary>
    Select,

    /// <summary>Expand a collapsible element (ExpandCollapsePattern, Expanded=true).</summary>
    Expand,

    /// <summary>Collapse a collapsible element (ExpandCollapsePattern, Expanded=false).</summary>
    Collapse,

    /// <summary>Set the element's value wholesale (ValuePattern.SetValue).</summary>
    SetValue,

    /// <summary>Move focus to the element (SetFocus).</summary>
    Focus,

    /// <summary>Type text (per-character, paced, 1,000-char cap).</summary>
    TypeText,

    /// <summary>Press one key (down/up pair).</summary>
    PressKey,

    /// <summary>
    /// CJ-P1-3 remainder: double-click the element — two full clicks within
    /// the system double-click threshold (paced). Requires an Element.
    /// </summary>
    DoubleClick,

    /// <summary>
    /// CJ-P1-3 remainder: right-button click on the element. Requires an
    /// Element.
    /// </summary>
    RightClick,

    /// <summary>Scroll the element (ScrollPattern).</summary>
    Scroll
}

/// <summary>
/// CJ-P1-3 remainder: modifiers held for a PressKey chord (ctrl+alt+del-style).
/// Delivered key-down before the key and key-up after, in reverse order.
/// </summary>
[Flags]
public enum KeyModifiers : byte
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

/// <summary>
/// A single input request handed to <see cref="InputService"/>.
/// </summary>
public sealed class InputRequest
{
    public InputActionKind Kind { get; init; }
    public InputMode Mode { get; init; } = InputMode.Background;

    /// <summary>UIA element to act on (pattern kinds); may be null for raw key types.</summary>
    public IUIElement? Element { get; init; }

    /// <summary>Text to type (TypeText) or value to set (SetValue).</summary>
    public string? Text { get; init; }

    /// <summary>Virtual-key code for PressKey (Win32 VK_ values).</summary>
    public uint? VirtualKey { get; init; }

    /// <summary>
    /// CJ-P1-3 remainder: modifiers held with <see cref="VirtualKey"/> for a
    /// PressKey chord. Key-down order Ctrl→Shift→Alt→Win before the key,
    /// key-up in reverse order after it. Ignored by non-key kinds.
    /// </summary>
    public KeyModifiers Modifiers { get; init; } = KeyModifiers.None;

    /// <summary>Whether Expand/Collapse should leave the element expanded.</summary>
    public bool Expanded { get; init; }

    /// <summary>The target's top-level window handle; used for ownership checks and the raw-post fallback.</summary>
    public IntPtr TargetWindow { get; init; }

    /// <summary>When true, the key stays held after the down/up pair so the safety layer can release it later.</summary>
    public bool Hold { get; init; }

    /// <summary>Direction for Scroll (up/down/left/right).</summary>
    public ScrollDirection? ScrollDirection { get; init; }

    /// <summary>Amount for Scroll (1-20, maps to Large/Small increments or percent).</summary>
    public int? ScrollAmount { get; init; }
}

/// <summary>
/// Why an action did not run, when it did not run.
/// </summary>
public enum InputFailReason
{
    None,
    /// <summary>The safety gate vetoed the action.</summary>
    Vetoed,
    /// <summary>Invalid request shape (e.g. PressKey without a VK).</summary>
    InvalidArgument,
    /// <summary>Drive mode started while the user held a guarded modifier.</summary>
    ModifierGuard,
    /// <summary>The target window is elevated; our hooks cannot deliver over it.</summary>
    ElevatedTarget,
    /// <summary>Drive type/press requires the target window to be the foreground window.</summary>
    ForegroundMismatch,
    /// <summary>Requested more than the 1,000-char type cap.</summary>
    OverLength,
    /// <summary>No UIA pattern supported and the window-ownership check failed.</summary>
    OwnershipCheckFailed,
    /// <summary>The raw post to the target window failed.</summary>
    PostFailed,
    /// <summary>SendInput did not accept all records (truncated).</summary>
    SendInputTruncated,
    /// <summary>Requested an unsupported action (e.g. background pointer move).</summary>
    Unsupported
}

/// <summary>
/// Which delivery path (if any) actually ran.
/// </summary>
public enum InputPathUsed
{
    None,
    /// <summary>A UIA pattern did the work.</summary>
    Pattern,
    /// <summary>Raw key posted to the target's own window (background fallback).</summary>
    RawPost,
    /// <summary>Tagged SendInput records (drive mode).</summary>
    SendInput
}

/// <summary>
/// Outcome of one <see cref="InputService.ExecuteAsync"/> call.
/// Never throws for expected failures — they are reported here so the
/// safety layer can surface an elevated-target warning instead of a crash.
/// </summary>
public sealed record InputResult
{
    public required bool Succeeded { get; init; }
    public required InputPathUsed Path { get; init; }
    public InputFailReason FailReason { get; init; }
    public string? Detail { get; init; }

    /// <summary>True when the type cap was hit and the input was truncated before sending.</summary>
    public bool WasTruncated { get; init; }

    /// <summary>Number of characters that could not be mapped to the keyboard layout (skipped).</summary>
    public int SkippedCharacters { get; init; }

    /// <summary>Real time consumed by paced waits, for telemetry.</summary>
    public long ElapsedPacingMs { get; init; }

    public static InputResult Ok(InputPathUsed path) => new() { Succeeded = true, Path = path };

    public static InputResult Ok(InputPathUsed path, string? detail) =>
        new() { Succeeded = true, Path = path, Detail = detail };

    public static InputResult Fail(InputFailReason reason, string detail) =>
        new() { Succeeded = false, Path = InputPathUsed.None, FailReason = reason, Detail = detail };
}