using System.Collections.Generic;

namespace CloudJump.App.Onboarding;

/// <summary>
/// P2-11 guide mode (§6.10): short per-step narration shown in the UI while a
/// Guide-mode session runs. Pure presentation — maps planner action types to
/// "what it will do and why" strings. No executor logic here; the narration is
/// derived from the same DryRunAction events the step timeline already shows.
/// </summary>
public static class GuideNarrations
{
    private static readonly Dictionary<string, (string What, string Why)> Map = new(System.StringComparer.OrdinalIgnoreCase)
    {
        ["click"] = ("Click the target element",
            "The planner picked this button or control from the app's accessibility tree. In dry-run it is only recorded, never sent."),
        ["type"] = ("Type text into the focused field",
            "This enters the text the task needs. In dry-run it is only recorded, never sent."),
        ["key"] = ("Press a key or keyboard shortcut",
            "This triggers the shortcut the task calls for. In dry-run it is only recorded, never sent."),
        ["scroll"] = ("Scroll the window",
            "This brings the next part of the UI into view. In dry-run it is only recorded, never sent."),
        ["open"] = ("Open an app or location",
            "This launches the app the task needs so later steps can act inside it. In dry-run it is only recorded, never sent."),
        ["wait"] = ("Wait for the UI to settle",
            "A short pause so the next step sees a stable screen. No input is involved."),
        ["done"] = ("Task complete",
            "The planner judged the task finished and is ending the session."),
    };

    /// <summary>Narration for one planner step: what it will do and why.</summary>
    public static string For(string actionType)
        => Map.TryGetValue(actionType, out var n)
            ? $"{n.What} — {n.Why}"
            : $"{actionType} — a planner-selected action. In dry-run it is only recorded, never sent.";
}
