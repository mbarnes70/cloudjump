using System;
using System.Globalization;

namespace CloudJump.InstantCmds;

/// <summary>
/// Matches model-free instant commands (docs/DESIGN.md §6.8) before any provider call (~1 ms budget).
/// Non-matching paths are allocation-free (span-based, no ToLower, no regex, no LINQ).
/// </summary>
public sealed class InstantCommandMatcher
{
    /// <summary>Default scroll step count when omitted (e.g., "scroll up").</summary>
    public const int DefaultScrollCount = 3;

    /// <summary>Minimum scroll step count.</summary>
    public const int MinScrollCount = 1;

    /// <summary>Maximum scroll step count.</summary>
    public const int MaxScrollCount = 20;

    /// <summary>Duration of the "again" / "a little more" window after a scroll command.</summary>
    public static readonly TimeSpan AgainWindow = TimeSpan.FromSeconds(15);

    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, bool> _folderExists;

    private DateTimeOffset? _lastScrollAt;
    private ScrollDirection _lastScrollDirection;
    private int _lastScrollCount;

    /// <summary>
    /// Creates a new matcher with optional injectable clock and folder-existence check.
    /// </summary>
    /// <param name="clock">Clock for time-based windows (defaults to <see cref="DateTimeOffset.UtcNow"/>).</param>
    /// <param name="folderExists">Predicate to classify existing folder paths for "open" (defaults to <see cref="System.IO.Directory.Exists"/>).</param>
    public InstantCommandMatcher(Func<DateTimeOffset>? clock = null, Func<string, bool>? folderExists = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _folderExists = folderExists ?? System.IO.Directory.Exists;
    }

    /// <summary>
    /// Attempts to match the given text to an instant command.
    /// </summary>
    /// <param name="text">Input text (case-insensitive, tolerant of trailing punctuation and whitespace).</param>
    /// <param name="cmd">The matched command if successful.</param>
    /// <returns>true if matched; false otherwise.</returns>
    public bool TryMatch(string text, out InstantCommand? cmd)
    {
        cmd = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        ReadOnlySpan<char> span = text.AsSpan();
        span = Trim(span);
        if (span.IsEmpty) return false;

        // Scroll first — updates internal state on match
        if (MatchScroll(span) is { } scroll)
        {
            RememberScroll(scroll);
            cmd = scroll;
            return true;
        }

        cmd = MatchAgain(span)
           ?? MatchTab(span)
           ?? MatchZoom(span)
           ?? MatchPress(span)
           ?? MatchClick(span)
           ?? MatchType(span)
           ?? MatchOpen(span);

        return cmd is not null;
    }

    // — Public helpers for testing —

    /// <summary>Clears recorded scroll history (useful between test cases sharing a matcher).</summary>
    public void Reset() => _lastScrollAt = null;

    // — Internal matchers —

    private InstantCommand? MatchScroll(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<char> rest = RestAfter(span, "scroll");
        if (rest.IsEmpty) return null;

        ScrollDirection direction;
        int consumed;
        if (StartsWithCi(rest, "up")) { direction = ScrollDirection.Up; consumed = 2; }
        else if (StartsWithCi(rest, "down")) { direction = ScrollDirection.Down; consumed = 4; }
        else return null;

        ReadOnlySpan<char> tail = rest[consumed..];
        int count = DefaultScrollCount;
        if (!tail.IsEmpty)
        {
            if (!char.IsWhiteSpace(tail[0])) return null; // e.g. "scroll upwards", "scroll up5"
            ReadOnlySpan<char> num = SkipWhitespace(tail);
            if (num.IsEmpty ||
                !int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out count)) return null;
            if (count < MinScrollCount || count > MaxScrollCount) return null;
        }

        return new InstantCommand
        {
            Kind = direction == ScrollDirection.Up ? InstantCommandKind.ScrollUp : InstantCommandKind.ScrollDown,
            Direction = direction,
            ScrollCount = count,
        };
    }

    private InstantCommand? MatchAgain(ReadOnlySpan<char> span)
    {
        if (!EqFlex(span, "again") && !EqFlex(span, "a little more")) return null;
        if (_lastScrollAt is not { } at) return null;
        TimeSpan elapsed = _clock() - at;
        if (elapsed < TimeSpan.Zero || elapsed > AgainWindow) return null;
        return new InstantCommand
        {
            Kind = InstantCommandKind.Again,
            Direction = _lastScrollDirection,
            ScrollCount = _lastScrollCount,
        };
    }

    private static InstantCommand? MatchTab(ReadOnlySpan<char> span)
    {
        if (EqFlex(span, "next tab")) return Simple(InstantCommandKind.NextTab);
        if (EqFlex(span, "previous tab") || EqFlex(span, "prev tab")) return Simple(InstantCommandKind.PreviousTab);
        return null;
    }

    private static InstantCommand? MatchZoom(ReadOnlySpan<char> span)
    {
        if (EqFlex(span, "zoom in")) return Simple(InstantCommandKind.ZoomIn);
        if (EqFlex(span, "zoom out")) return Simple(InstantCommandKind.ZoomOut);
        return null;
    }

    private static InstantCommand? MatchPress(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<char> rest = RestAfter(span, "press");
        if (rest.IsEmpty) return null;

        ModifierMask modifiers = ModifierMask.None;
        while (true)
        {
            if (StartsWithCi(rest, "ctrl+")) { modifiers |= ModifierMask.Ctrl; rest = rest[5..]; }
            else if (StartsWithCi(rest, "shift+")) { modifiers |= ModifierMask.Shift; rest = rest[6..]; }
            else if (StartsWithCi(rest, "alt+")) { modifiers |= ModifierMask.Alt; rest = rest[4..]; }
            else if (StartsWithCi(rest, "win+")) { modifiers |= ModifierMask.Win; rest = rest[4..]; }
            else break;
        }
        if (rest.IsEmpty || !TryParseKeyName(rest, out KeyName key)) return null;
        return new InstantCommand
        {
            Kind = InstantCommandKind.PressKey,
            Key = key,
            Modifiers = modifiers,
        };
    }

    private static InstantCommand? MatchClick(ReadOnlySpan<char> span)
    {
        if (EqFlex(span, "click")) return Simple(InstantCommandKind.Click);
        if (EqFlex(span, "double click") || EqFlex(span, "double-click")) return Simple(InstantCommandKind.DoubleClick);
        if (EqFlex(span, "right click") || EqFlex(span, "right-click")) return Simple(InstantCommandKind.RightClick);
        return null;
    }

    private static InstantCommand? MatchType(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<char> rest = RestAfter(span, "type");
        if (rest.IsEmpty) return null;

        if (rest[0] == '"')
        {
            ReadOnlySpan<char> inner = rest[1..];
            int close = -1;
            for (int i = 0; i < inner.Length; i++)
                if (inner[i] == '"') { close = i; break; }
            if (close < 0) return null; // unterminated quote
            if (close + 1 != inner.Length) return null; // trailing junk after closing quote
            return new InstantCommand
            {
                Kind = InstantCommandKind.TypeText,
                Text = inner[..close].ToString(),
            };
        }

        return new InstantCommand
        {
            Kind = InstantCommandKind.TypeText,
            Text = rest.ToString(),
        };
    }

    private InstantCommand? MatchOpen(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<char> rest = RestAfter(span, "open");
        if (rest.IsEmpty) return null;

        string target = rest.ToString();
        OpenTargetKind kind;
        if (StartsWithCi(rest, "http://") || StartsWithCi(rest, "https://")) kind = OpenTargetKind.Url;
        else if (StartsWithCi(rest, "mailto:")) kind = OpenTargetKind.Mailto;
        else if (_folderExists(target)) kind = OpenTargetKind.Folder;
        else kind = OpenTargetKind.App;

        return new InstantCommand
        {
            Kind = InstantCommandKind.Open,
            OpenTarget = kind,
            OpenArgument = target,
        };
    }

    // — Helpers —

    private static ReadOnlySpan<char> Trim(ReadOnlySpan<char> span)
    {
        while (!span.IsEmpty && char.IsWhiteSpace(span[0])) span = span[1..];
        while (!span.IsEmpty)
        {
            char c = span[^1];
            if (char.IsWhiteSpace(c) || c == '.' || c == '!' || c == '?') span = span[..^1];
            else break;
        }
        return span;
    }

    private static ReadOnlySpan<char> SkipWhitespace(ReadOnlySpan<char> span)
    {
        int i = 0;
        while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
        return span[i..];
    }

    /// <summary>
    /// Returns the span after <paramref name="keyword"/> iff the keyword matches at the start (case-insensitive)
    /// and is followed by whitespace or end-of-input. Returns empty for "no match" or "no boundary".
    /// </summary>
    private static ReadOnlySpan<char> RestAfter(ReadOnlySpan<char> span, string keyword)
    {
        if (!StartsWithCi(span, keyword)) return ReadOnlySpan<char>.Empty;
        ReadOnlySpan<char> rest = span[keyword.Length..];
        if (rest.IsEmpty) return rest;
        if (!char.IsWhiteSpace(rest[0])) return ReadOnlySpan<char>.Empty; // "scrollup", "typehello", etc.
        return SkipWhitespace(rest);
    }

    private static bool StartsWithCi(ReadOnlySpan<char> span, string prefix)
    {
        if (prefix.Length > span.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
            if (char.ToUpperInvariant(span[i]) != char.ToUpperInvariant(prefix[i])) return false;
        return true;
    }

    private static bool Eq(ReadOnlySpan<char> span, string text)
        => span.Length == text.Length && StartsWithCi(span, text);

    /// <summary>
    /// Flexible equality: case-insensitive, collapses runs of whitespace in <paramref name="span"/>
    /// against single spaces in <paramref name="phrase"/>.
    /// </summary>
    private static bool EqFlex(ReadOnlySpan<char> span, string phrase)
    {
        int p = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsWhiteSpace(c))
            {
                if (p >= phrase.Length || phrase[p] != ' ') return false;
                p++;
                while (i + 1 < span.Length && char.IsWhiteSpace(span[i + 1])) i++;
                continue;
            }
            if (p >= phrase.Length || char.ToUpperInvariant(c) != char.ToUpperInvariant(phrase[p])) return false;
            p++;
        }
        return p == phrase.Length;
    }

    private static bool TryParseKeyName(ReadOnlySpan<char> span, out KeyName key)
    {
        key = KeyName.None;
        if (span.Length == 1)
        {
            char c = span[0];
            char lower = char.ToLowerInvariant(c);
            if (lower is >= 'a' and <= 'z')
            {
                key = (KeyName)((int)KeyName.A + (lower - 'a'));
                return true;
            }
            if (lower is >= '0' and <= '9')
            {
                key = (KeyName)((int)KeyName.D0 + (lower - '0'));
                return true;
            }
            return false;
        }

        // F1..F24 (case-insensitive)
        if (span.Length is >= 2 and <= 3 &&
            char.ToUpperInvariant(span[0]) == 'F' &&
            int.TryParse(span[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int f) &&
            f is >= 1 and <= 24)
        {
            key = (KeyName)((int)KeyName.F1 + f - 1);
            return true;
        }

        if (Eq(span, "enter")) { key = KeyName.Enter; return true; }
        if (Eq(span, "esc") || Eq(span, "escape")) { key = KeyName.Escape; return true; }
        if (Eq(span, "tab")) { key = KeyName.Tab; return true; }
        if (Eq(span, "space")) { key = KeyName.Space; return true; }
        if (Eq(span, "backspace")) { key = KeyName.Backspace; return true; }
        if (Eq(span, "delete") || Eq(span, "del")) { key = KeyName.Delete; return true; }
        if (Eq(span, "home")) { key = KeyName.Home; return true; }
        if (Eq(span, "end")) { key = KeyName.End; return true; }
        if (Eq(span, "pageup")) { key = KeyName.PageUp; return true; }
        if (Eq(span, "pagedn") || Eq(span, "pagedown")) { key = KeyName.PageDown; return true; }
        if (Eq(span, "left")) { key = KeyName.Left; return true; }
        if (Eq(span, "right")) { key = KeyName.Right; return true; }
        if (Eq(span, "up")) { key = KeyName.Up; return true; }
        if (Eq(span, "down")) { key = KeyName.Down; return true; }
        return false;
    }

    private static InstantCommand Simple(InstantCommandKind kind)
        => new() { Kind = kind };

    private void RememberScroll(InstantCommand cmd)
    {
        _lastScrollAt = _clock();
        _lastScrollDirection = cmd.Direction;
        _lastScrollCount = cmd.ScrollCount;
    }
}