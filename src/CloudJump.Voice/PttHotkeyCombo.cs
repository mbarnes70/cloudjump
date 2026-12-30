namespace CloudJump.Voice;

/// <summary>
/// A parsed push-to-talk hotkey combination: one primary key plus one or more
/// of the Ctrl / Alt / Shift modifiers. This is the typed form of the
/// <c>VoiceSettings.PttHotkey</c> string setting (e.g. "Ctrl+Space") — before
/// RM-0.2.0 the setting was persisted but never read (decorative).
/// </summary>
/// <remarks>
/// Parsing is deliberately strict and fails closed: <see cref="TryParse"/>
/// never throws and never returns a half-valid combo. Callers fall back to
/// <see cref="Default"/> (Ctrl+Space) when parsing fails, so a malformed
/// setting can only ever leave push-to-talk on the documented default, never
/// dead or on an unintended key.
/// </remarks>
public readonly struct PttHotkeyCombo
{
    /// <summary>The non-modifier key that must be held (e.g. Space = 0x20).</summary>
    public uint PrimaryVk { get; }

    /// <summary>Whether Ctrl is part of the combination.</summary>
    public bool Ctrl { get; }

    /// <summary>Whether Alt is part of the combination.</summary>
    public bool Alt { get; }

    /// <summary>Whether Shift is part of the combination.</summary>
    public bool Shift { get; }

    /// <summary>Canonical human-readable form (e.g. "Ctrl+Alt+M").</summary>
    public string Description { get; }

    private PttHotkeyCombo(uint primaryVk, bool ctrl, bool alt, bool shift, string description)
    {
        PrimaryVk = primaryVk;
        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
        Description = description;
    }

    /// <summary>The design default: Ctrl+Space (DESIGN.md §6.5).</summary>
    public static PttHotkeyCombo Default { get; } =
        new(VkSpace, ctrl: true, alt: false, shift: false, description: "Ctrl+Space");

    /// <summary>Virtual-key code for Space (kept alongside the parser for tests/callers).</summary>
    public const uint VkSpace = 0x20;

    /// <summary>Virtual-key code for Left/Right Ctrl (generic VK_CONTROL).</summary>
    public const uint VkControl = 0x11;

    /// <summary>Virtual-key code for Left/Right Alt (generic VK_MENU).</summary>
    public const uint VkMenu = 0x12;

    /// <summary>Virtual-key code for Left/Right Shift.</summary>
    public const uint VkShift = 0x10;

    /// <summary>
    /// Parses a "Ctrl+Space"-style combination string. Modifiers (Ctrl/Control,
    /// Alt, Shift — case-insensitive, '+' separated, whitespace tolerated) may
    /// appear in any order; exactly one primary key is required. Known keys:
    /// Space, Enter, Tab, A–Z, 0–9, F1–F12.
    /// </summary>
    /// <param name="text">The configured string (may be null/empty).</param>
    /// <param name="combo">The parsed combination when this returns true.</param>
    /// <param name="error">A human-readable reason when this returns false.</param>
    public static bool TryParse(string? text, out PttHotkeyCombo combo, out string? error)
    {
        combo = Default;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "hotkey string is empty";
            return false;
        }

        bool ctrl = false, alt = false, shift = false;
        uint? primaryVk = null;
        string? primaryName = null;

        foreach (var raw in text.Split('+'))
        {
            var token = raw.Trim();
            if (token.Length == 0)
            {
                error = $"empty token in '{text.Trim()}'";
                return false;
            }

            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    if (ctrl)
                    {
                        error = $"duplicate modifier 'Ctrl' in '{text.Trim()}'";
                        return false;
                    }
                    ctrl = true;
                    continue;
                case "alt":
                    if (alt)
                    {
                        error = $"duplicate modifier 'Alt' in '{text.Trim()}'";
                        return false;
                    }
                    alt = true;
                    continue;
                case "shift":
                    if (shift)
                    {
                        error = $"duplicate modifier 'Shift' in '{text.Trim()}'";
                        return false;
                    }
                    shift = true;
                    continue;
            }

            if (!TryMapKey(token, out var vk, out var canonical))
            {
                error = $"unknown key '{token}' in '{text.Trim()}'";
                return false;
            }

            if (primaryVk is not null)
            {
                error = $"multiple primary keys ('{primaryName}' and '{token}') in '{text.Trim()}'";
                return false;
            }

            primaryVk = vk;
            primaryName = canonical;
        }

        if (primaryVk is null)
        {
            error = $"no primary key in '{text.Trim()}' (modifiers alone cannot be a hotkey)";
            return false;
        }

        if (!ctrl && !alt && !shift)
        {
            error = $"no modifier in '{text.Trim()}' (a bare key would fire on ordinary typing)";
            return false;
        }

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(primaryName!);

        combo = new PttHotkeyCombo(primaryVk.Value, ctrl, alt, shift, string.Join("+", parts));
        return true;
    }

    /// <summary>
    /// The keys the controller must watch for this combination: the primary
    /// key plus each required modifier, as (virtual-key, display-name) pairs.
    /// </summary>
    internal (uint Vk, string Name)[] WatchedKeys()
    {
        var keys = new List<(uint, string)>(4);
        if (Ctrl) keys.Add((VkControl, "Ctrl"));
        if (Alt) keys.Add((VkMenu, "Alt"));
        if (Shift) keys.Add((VkShift, "Shift"));
        keys.Add((PrimaryVk, PrimaryKeyName()));
        return keys.ToArray();
    }

    private string PrimaryKeyName()
    {
        // Recover the canonical name from the description's last segment.
        var idx = Description.LastIndexOf('+');
        return idx >= 0 ? Description[(idx + 1)..] : Description;
    }

    private static bool TryMapKey(string token, out uint vk, out string canonical)
    {
        vk = 0;
        canonical = token;

        if (token.Length == 1)
        {
            var c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z')
            {
                vk = (uint)c; // VK 0x41..0x5A
                canonical = c.ToString();
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                vk = (uint)c; // VK 0x30..0x39
                canonical = c.ToString();
                return true;
            }
            return false;
        }

        switch (token.ToLowerInvariant())
        {
            case "space": vk = VkSpace; canonical = "Space"; return true;
            case "enter": vk = 0x0D; canonical = "Enter"; return true;
            case "tab": vk = 0x09; canonical = "Tab"; return true;
        }

        if (token.Length is 2 or 3
            && (token[0] == 'F' || token[0] == 'f')
            && int.TryParse(token.AsSpan(1), out var fn)
            && fn is >= 1 and <= 12)
        {
            vk = (uint)(0x70 + fn - 1); // VK_F1..VK_F12
            canonical = $"F{fn}";
            return true;
        }

        return false;
    }
}
