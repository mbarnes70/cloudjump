namespace CloudJump.Safety;

/// <summary>The kinds of raw input event the monitor surfaces.</summary>
public enum RawInputKind
{
    KeyDown,
    KeyUp,
    MouseDown,
    MouseUp,
    MouseMove,
    Wheel,
}

/// <summary>
/// One observed low-level input event. <see cref="ExtraInfo"/> carries the
/// SendInput <c>dwExtraInfo</c> tag so the safety layer can tell the agent's own
/// synthetic input apart from the user's (used by takeover detection).
/// </summary>
/// <param name="Kind">What kind of event this is.</param>
/// <param name="Vk">Virtual-key code (keyboard events only; 0 otherwise).</param>
/// <param name="ExtraInfo">The <c>dwExtraInfo</c> tag stamped by the sender.</param>
/// <param name="TimestampMs">Monotonic-ish timestamp in milliseconds.</param>
public readonly record struct RawInputEvent(RawInputKind Kind, uint Vk, IntPtr ExtraInfo, long TimestampMs)
{
    /// <summary>A key-down for <paramref name="vk"/>.</summary>
    public static RawInputEvent Key(uint vk, long ts = 0) => new(RawInputKind.KeyDown, vk, IntPtr.Zero, ts);

    /// <summary>A key-up for <paramref name="vk"/>.</summary>
    public static RawInputEvent KeyUp(uint vk, long ts = 0) => new(RawInputKind.KeyUp, vk, IntPtr.Zero, ts);

    /// <summary>A mouse button down.</summary>
    public static RawInputEvent MouseDown(long ts = 0) => new(RawInputKind.MouseDown, 0, IntPtr.Zero, ts);

    /// <summary>A mouse button up.</summary>
    public static RawInputEvent MouseUp(long ts = 0) => new(RawInputKind.MouseUp, 0, IntPtr.Zero, ts);

    /// <summary>A mouse move.</summary>
    public static RawInputEvent Move(long ts = 0) => new(RawInputKind.MouseMove, 0, IntPtr.Zero, ts);

    /// <summary>A mouse move stamped with a synthetic-input tag.</summary>
    public static RawInputEvent TaggedMove(IntPtr extraInfo, long ts = 0) => new(RawInputKind.MouseMove, 0, extraInfo, ts);
}

/// <summary>
/// A source of raw low-level input observations. The production implementation
/// is <see cref="Win32RawInputMonitor"/>; tests supply a fake. The SafetyService
/// subscribes to <see cref="InputObserved"/> to drive the kill switch and
/// takeover detection.
/// </summary>
public interface IRawInputMonitor : IDisposable
{
    /// <summary>True once the monitor is actively observing.</summary>
    bool IsActive { get; }

    /// <summary>
    /// Begin observing. Returns <c>false</c> (fail-closed) if the underlying
    /// hooks cannot be installed; <paramref name="error"/> explains why.
    /// </summary>
    bool TryStart(out string? error);

    /// <summary>Raised for every observed input event. Handlers must be fast.</summary>
    event Action<RawInputEvent>? InputObserved;

    /// <summary>Stop observing and release any held resources.</summary>
    void Stop();
}