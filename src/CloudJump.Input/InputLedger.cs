namespace CloudJump.Input;

/// <summary>
/// One entry in the hold ledger: a key or button that is currently held down
/// by us (no paired up-press has been sent yet). Carries the delivery
/// context so <c>ForceReleaseAll</c> can release through the same transport
/// that held it: drive holds release via tagged SendInput, background holds
/// release via a WM_KEYUP / mouse-up post to the owning window.
/// </summary>
public sealed record HoldEntry(bool IsMouse, uint Vk, MouseButton Button, bool IsDrive, IntPtr Hwnd, int X, int Y)
{
    public string Describe() => IsMouse
        ? $"button {Button} {(IsDrive ? "(drive)" : "(posted to 0x" + Hwnd.ToString("X") + ")")}"
        : $"key 0x{Vk:X04} {(IsDrive ? "(drive)" : "(posted to 0x" + Hwnd.ToString("X") + ")")}";
}

/// <summary>
/// Tracks every key/button we are holding so the safety layer can release
/// all of them on Esc-twice / takeover / truncation. The ledger is
/// transport-agnostic: it records intentions, and <see cref="InputService.ForceReleaseAll"/>
/// flushes the releases through the sink.
/// </summary>
public sealed class InputLedger
{
    private readonly List<HoldEntry> _held = new();
    private readonly object _gate = new();

    public IReadOnlyList<HoldEntry> Held
    {
        get
        {
            lock (_gate)
                return _held.ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _held.Count;
        }
    }

    public void HoldKey(uint vk, bool isDrive, IntPtr hwnd = default)
    {
        lock (_gate)
            _held.Add(new HoldEntry(false, vk, MouseButton.Left, isDrive, hwnd, 0, 0));
    }

    public void HoldButton(MouseButton button, bool isDrive, IntPtr hwnd = default, int x = 0, int y = 0)
    {
        lock (_gate)
            _held.Add(new HoldEntry(true, 0, button, isDrive, hwnd, x, y));
    }

    /// <summary>Remove one held key (its paired up-press was sent).</summary>
    public void ReleaseKey(uint vk, bool isDrive)
    {
        RemoveFirst(e => !e.IsMouse && e.Vk == vk && e.IsDrive == isDrive);
    }

    public void ReleaseButton(MouseButton button, bool isDrive)
    {
        RemoveFirst(e => e.IsMouse && e.Button == button && e.IsDrive == isDrive);
    }

    private void RemoveFirst(Predicate<HoldEntry> match)
    {
        lock (_gate)
        {
            for (int i = _held.Count - 1; i >= 0; i--)
            {
                if (match(_held[i]))
                {
                    _held.RemoveAt(i);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Remove everything and hand back the entries that still need a release.
    /// Idempotent: a second call returns an empty list.
    /// </summary>
    public IReadOnlyList<HoldEntry> Drain()
    {
        lock (_gate)
        {
            var all = _held.ToList();
            _held.Clear();
            return all;
        }
    }
}
