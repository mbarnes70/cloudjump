namespace CloudJump.Safety;

/// <summary>
/// Detects the "Esc twice" kill switch (DESIGN.md §6.4: two Esc keydowns within
/// a short window stop everything). Pure and clock-injected so it is fully
/// deterministic under test.
/// </summary>
public sealed class KillSwitchDetector
{
    /// <summary>The virtual-key code for the Escape key.</summary>
    public const uint VkEscape = 0x1B;

    private static readonly long Never = long.MinValue / 2;

    private readonly int _windowMs;
    private readonly Func<long> _clock;
    private readonly object _gate = new();
    private long _lastEscMs = Never;

    /// <param name="windowMs">Two Escs closer than this (inclusive) trigger the kill.</param>
    /// <param name="clock">Monotonic millisecond clock; injectable for tests.</param>
    public KillSwitchDetector(int windowMs, Func<long>? clock = null)
    {
        if (windowMs <= 0) throw new ArgumentOutOfRangeException(nameof(windowMs), "Window must be positive.");
        _windowMs = windowMs;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>The configured detection window, in milliseconds.</summary>
    public int WindowMs => _windowMs;

    /// <summary>
    /// Feed a raw input event. Returns <c>true</c> only when this event completes
    /// an Esc-twice kill (i.e. it is the second Esc inside the window).
    /// </summary>
    public bool Observe(RawInputEvent e)
    {
        if (e.Kind != RawInputKind.KeyDown || e.Vk != VkEscape) return false;
        return OnEscape();
    }

    /// <summary>
    /// Feed an Escape key-down directly (for tests). Returns <c>true</c> on the
    /// kill. The first Esc only arms the detector; the second inside the window
    /// fires. Firing resets the detector so a third Esc does not immediately
    /// re-fire.
    /// </summary>
    public bool OnEscape()
    {
        long now = _clock();
        lock (_gate)
        {
            if (_lastEscMs != Never && now - _lastEscMs <= _windowMs)
            {
                _lastEscMs = Never; // reset after firing
                return true;
            }
            _lastEscMs = now;
            return false;
        }
    }

    /// <summary>Reset the detector (e.g. after a restart).</summary>
    public void Reset()
    {
        lock (_gate) _lastEscMs = Never;
    }
}