namespace CloudJump.Input;

/// <summary>
/// A single coordinate-based input record for SendInput (mouse move, button, wheel).
/// Extends <see cref="SyntheticInputRecord"/> semantic fields with absolute
/// screen coordinates (X, Y) and wheel delta. Coordinates are normalized to the
/// 0..65535 range required by SendInput's MOUSEEVENTF_ABSOLUTE internally.
/// </summary>
/// <param name="IsDown">True for button down, false for button up.</param>
/// <param name="Vk">Virtual key code (0 for mouse events).</param>
/// <param name="IsMouse">True for mouse events, false for keyboard.</param>
/// <param name="Button">Which mouse button (Left/Right/Middle).</param>
/// <param name="Hold">True to hold the button down (no corresponding up event).</param>
/// <param name="X">Absolute screen X coordinate in physical PIXELS (sanity-checked
/// -32768..65535 at the gated entry; normalized to the virtual desktop 0..65535 space
/// inside the sink, which subtracts SM_XVIRTUALSCREEN — so negative X/Y for monitors
/// left of / above the primary are valid input).</param>
/// <param name="Y">Absolute screen Y coordinate in physical PIXELS (sanity-checked
/// -32768..65535 at the gated entry; normalized to the virtual desktop 0..65535 space
/// inside the sink, which subtracts SM_YVIRTUALSCREEN — so negative X/Y for monitors
/// left of / above the primary are valid input).</param>
/// <param name="WheelDelta">Wheel delta (positive = forward/away, negative = backward/toward).</param>
/// <param name="IsMove">True for a pure move event (no button state change).</param>
/// <param name="Time">Optional timestamp (0 = let system stamp).</param>
/// <param name="ExtraInfo">Tag injected via dwExtraInfo (e.g. InputService.DefaultTag).</param>
/// <param name="IsHWheel">True for horizontal-wheel records (selects MOUSEEVENTF_HWHEEL 0x1000
/// instead of MOUSEEVENTF_WHEEL 0x0800); only meaningful when <c>WheelDelta != 0</c>.</param>
public sealed record CoordinateInputRecord(
    bool IsDown = false,
    uint Vk = 0,
    bool IsMouse = true,
    MouseButton Button = MouseButton.Left,
    bool Hold = false,
    int X = 0,
    int Y = 0,
    int WheelDelta = 0,
    bool IsMove = false,
    uint Time = 0,
    ulong ExtraInfo = 0,
    bool IsHWheel = false
)
{
    /// <summary>
    /// Computed MOUSEEVENTF_* flags based on semantic fields.
    /// </summary>
    public uint Flags => ComputeFlags();

    /// <summary>
    /// Computed Data field (wheel delta) based on semantic fields.
    /// </summary>
    public uint Data => WheelDelta != 0 ? (uint)WheelDelta : 0u;

    /// <summary>Creates a mouse-move record to the specified absolute coordinates.</summary>
    public static CoordinateInputRecord Move(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: false, Vk: 0, IsMouse: true, Button: MouseButton.Left, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: true, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a left-button-down record at the specified coordinates.</summary>
    public static CoordinateInputRecord LeftDown(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: true, Vk: 0, IsMouse: true, Button: MouseButton.Left, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a left-button-up record at the specified coordinates.</summary>
    public static CoordinateInputRecord LeftUp(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: false, Vk: 0, IsMouse: true, Button: MouseButton.Left, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a right-button-down record at the specified coordinates.</summary>
    public static CoordinateInputRecord RightDown(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: true, Vk: 0, IsMouse: true, Button: MouseButton.Right, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a right-button-up record at the specified coordinates.</summary>
    public static CoordinateInputRecord RightUp(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: false, Vk: 0, IsMouse: true, Button: MouseButton.Right, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a middle-button-down record at the specified coordinates.</summary>
    public static CoordinateInputRecord MiddleDown(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: true, Vk: 0, IsMouse: true, Button: MouseButton.Middle, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a middle-button-up record at the specified coordinates.</summary>
    public static CoordinateInputRecord MiddleUp(int x, int y, ulong extraInfo = 0) =>
        new(IsDown: false, Vk: 0, IsMouse: true, Button: MouseButton.Middle, Hold: false,
            X: x, Y: y, WheelDelta: 0, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a vertical-wheel record at the specified coordinates.</summary>
    /// <param name="delta">Wheel delta (positive = forward/away, negative = backward/toward).</param>
    public static CoordinateInputRecord Wheel(int x, int y, int delta, ulong extraInfo = 0) =>
        new(IsDown: false, Vk: 0, IsMouse: true, Button: MouseButton.Left, Hold: false,
            X: x, Y: y, WheelDelta: delta, IsMove: false, Time: 0, ExtraInfo: extraInfo);

    /// <summary>Creates a horizontal-wheel record at the specified coordinates.</summary>
    /// <param name="delta">Wheel delta (positive = right, negative = left).</param>
    public static CoordinateInputRecord HWheel(int x, int y, int delta, ulong extraInfo = 0) =>
        new(IsDown: false, Vk: 0, IsMouse: true, Button: MouseButton.Left, Hold: false,
            X: x, Y: y, WheelDelta: delta, IsMove: false, Time: 0, ExtraInfo: extraInfo,
            IsHWheel: true);

    /// <summary>
    /// Computes MOUSEEVENTF_* flags from semantic fields.
    /// Note: MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK are included for all
    /// mouse events — coordinates are normalized against the VIRTUAL DESKTOP
    /// metrics (SM_*VIRTUALSCREEN), so SendInput must interpret them in the same
    /// space (proposal §2.1-§2.3; omitting VIRTUALDESK mis-places coords on
    /// multi-monitor setups).
    /// </summary>
    private uint ComputeFlags()
    {
        const uint Absolute = 0x8000u;
        const uint VirtualDesk = 0x4000u;

        if (IsMove)
            return 0x0001u | Absolute | VirtualDesk; // MOUSEEVENTF_MOVE

        if (WheelDelta != 0)
        {
            // CJ-CORE-6: horizontal wheel maps to MOUSEEVENTF_HWHEEL (0x1000),
            // vertical stays MOUSEEVENTF_WHEEL (0x0800) — the shared Data field
            // is the wheel delta in both cases; only the flag selects the axis.
            return (IsHWheel ? 0x1000u : 0x0800u) | Absolute | VirtualDesk;
        }

        // Button down/up
        return Button switch
        {
            MouseButton.Left => IsDown ? 0x0002u : 0x0004u,   // LeftDown / LeftUp
            MouseButton.Right => IsDown ? 0x0008u : 0x0010u,  // RightDown / RightUp
            MouseButton.Middle => IsDown ? 0x0020u : 0x0040u, // MiddleDown / MiddleUp
            _ => IsDown ? 0x0002u : 0x0004u
        } | Absolute | VirtualDesk;
    }

    /// <summary>
    /// MOUSEEVENTF_* constants matching user32.dll. Used for reference/comparison.
    /// </summary>
    public static class MouseEventFlags
    {
        public const uint Move = 0x0001;
        public const uint LeftDown = 0x0002;
        public const uint LeftUp = 0x0004;
        public const uint RightDown = 0x0008;
        public const uint RightUp = 0x0010;
        public const uint MiddleDown = 0x0020;
        public const uint MiddleUp = 0x0040;
        public const uint Wheel = 0x0800;
        public const uint HWheel = 0x1000;
        public const uint Absolute = 0x8000;
        public const uint VirtualDesk = 0x4000;
    }
}