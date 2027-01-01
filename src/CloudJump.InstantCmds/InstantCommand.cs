namespace CloudJump.InstantCmds;

/// <summary>Which instant command matched (docs/DESIGN.md §6.8).</summary>
public enum InstantCommandKind : byte
{
    ScrollUp,
    ScrollDown,
    NextTab,
    PreviousTab, // covers both "previous tab" and "prev tab"
    ZoomIn,
    ZoomOut,
    PressKey,
    Click,
    DoubleClick,
    RightClick,
    TypeText,
    Open,
    /// <summary>Repeat the last scroll command ("again" / "a little more").</summary>
    Again,
}

/// <summary>Scroll direction for scroll commands.</summary>
public enum ScrollDirection : byte
{
    Up,
    Down,
}

/// <summary>Classification of the target of an <see cref="InstantCommandKind.Open"/> command.</summary>
public enum OpenTargetKind : byte
{
    Url,   // http:// or https://
    Mailto, // mailto:
    Folder, // existing folder path
    App,   // application name
}

/// <summary>A key name for press commands.</summary>
public enum KeyName : byte
{
    None = 0,
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    Enter,
    Escape,
    Tab,
    Space,
    Backspace,
    Delete,
    Home,
    End,
    PageUp,
    PageDown,
    Left,
    Right,
    Up,
    Down,
}

/// <summary>Held modifiers for a key press.</summary>
[Flags]
public enum ModifierMask : byte
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

/// <summary>
/// Plain data carrier for a matched instant command: enum kind + typed parameters,
/// no logic inside — serializable to the wire protocol as-is (System.Text.Json friendly).
/// </summary>
public sealed record InstantCommand
{
    /// <summary>Which instant command matched.</summary>
    public required InstantCommandKind Kind { get; init; }

    /// <summary>Scroll direction (ScrollUp / ScrollDown / Again commands).</summary>
    public ScrollDirection Direction { get; init; }

    /// <summary>Number of scroll steps (default 3; Again repeats the last count).</summary>
    public int ScrollCount { get; init; }

    /// <summary>Key to press (PressKey commands).</summary>
    public KeyName Key { get; init; }

    /// <summary>Held modifiers (PressKey commands).</summary>
    public ModifierMask Modifiers { get; init; }

    /// <summary>Text to type (TypeText commands).</summary>
    public string? Text { get; init; }

    /// <summary>Classification of the open target (Open commands).</summary>
    public OpenTargetKind? OpenTarget { get; init; }

    /// <summary>
    /// Open target for Open commands. For Url/Mailto/Folder this is the raw target
    /// exactly as spoken; for App it is the resolved canonical executable name
    /// (e.g. "note pad" / "notepad.exe" -> "notepad"). User#3: an unknown app that
    /// cannot be resolved produces NO instant match (defers to the planner) rather
    /// than a bogus target.
    /// </summary>
    public string? OpenArgument { get; init; }
}