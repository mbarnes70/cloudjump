using CloudJump.Core.Settings;

namespace CloudJump.App.Onboarding;

/// <summary>
/// FB-18 (F1/F2) + FB-14: the single source of the honest, user-facing words
/// for each session mode, plus the "next action" notes shown when a no-op or
/// failed turn lands. Pure string helpers (no executor logic) so the
/// first-run onboarding dialog and the main-window mode indicator always use
/// the same wording.
/// FB-14 (user-approved 2026-12-25): plain-language labels per
/// docs/PROPOSAL-session-mode-language.md §3-§4 — friendly name shown large
/// with the original engineer name kept in parentheses (§7.1 resolved: keep
/// the parentheticals). Internal identifiers (SessionMode enum values,
/// settings JSON, log lines, test names) stay DryRun/Guide/Background/Drive
/// verbatim; only these user-facing strings carry the new names.
/// The <see cref="ModeSettings.DefaultMode"/> default is
/// <see cref="SessionMode.DryRun"/> — Rehearse, plan-only, executes nothing.
/// </summary>
public static class SessionModeDescriptions
{
    // === FB-14 §3: approved plain-language labels + subtitles ===

    /// <summary>FB-14 §3: display label — friendly name with the engineer name in parentheses.</summary>
    public static string Label(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => "Rehearse (DryRun)",
        SessionMode.Guide => "Explain (Guide)",
        SessionMode.Background => "Quiet mode (Background)",
        SessionMode.Drive => "Hands-on (Drive)",
        _ => mode.ToString(),
    };

    /// <summary>FB-14 §3: one-line subtitle — what actually happens on the user's machine.</summary>
    public static string Subtitle(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => "Shows what it would do, step by step — touches nothing on your PC.",
        SessionMode.Guide => "Watches your screen and talks you through it — read-only, never acts.",
        SessionMode.Background => "Does the task for you inside the app — your mouse and keyboard stay put.",
        SessionMode.Drive => "Actually moves your mouse and types — full control, opt-in required.",
        _ => string.Empty,
    };

    /// <summary>FB-14 §4.1: onboarding "best for" line (Rehearse is the pre-selected default).</summary>
    public static string BestFor(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => "Best for: first runs, untested commands, cautious setups.",
        SessionMode.Guide => "Best for: learning what CloudJump can do, step-by-step guidance.",
        SessionMode.Background => "Best for: everyday tasks in one app, while you do something else.",
        SessionMode.Drive => "Best for: apps without accessibility support; needs the opt-in checkbox.",
        _ => string.Empty,
    };

    /// <summary>FB-14 §3: default-mode recommendation copy for onboarding.</summary>
    public static string DefaultModeRecommendation() =>
        "Start with Rehearse. When you're comfortable that the plans look right, switch to Quiet for hands-off execution, or Hands-on (opt-in) for full control.";

    /// <summary>FB-14 §4.1: one onboarding mode row — label + subtitle + best-for, verbatim approved copy.</summary>
    public static string ModeRow(SessionMode mode) => $"{Label(mode)} — {Subtitle(mode)} {BestFor(mode)}";

    /// <summary>
    /// Plain-language "what this mode does" — surfaced in onboarding (F1) and
    /// the mode-indicator tooltip. DryRun is flagged as the default.
    /// </summary>
    public static string Describe(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => $"{Label(mode)} — the default: {Subtitle(mode)}",
        SessionMode.Guide => $"{Label(mode)}: {Subtitle(mode)}",
        SessionMode.Background => $"{Label(mode)}: {Subtitle(mode)}",
        SessionMode.Drive => $"{Label(mode)}: {Subtitle(mode)}",
        _ => mode.ToString(),
    };

    /// <summary>
    /// FB-14 §4.2: short always-on label for the main-window mode indicator.
    /// </summary>
    public static string Indicator(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => "Rehearse (DryRun) — plans only, nothing runs",
        SessionMode.Guide => "Explain (Guide) — read-only narration",
        SessionMode.Background => "Quiet (Background) — works inside the app",
        SessionMode.Drive => "Hands-on (Drive) — real input, opt-in",
        _ => mode.ToString(),
    };

    /// <summary>A no-op mode records/plans but never sends input to your apps.</summary>
    public static bool IsNoOp(SessionMode mode) => mode is SessionMode.DryRun or SessionMode.Guide;

    /// <summary>F2: how a user in a no-op mode switches to one that actually executes.</summary>
    public static string SwitchHint(SessionMode mode) =>
        IsNoOp(mode)
            ? $"To make CloudJump actually act, open Settings \u2192 Session Mode and choose {Label(SessionMode.Background)}, or {Label(SessionMode.Drive)} with the opt-in checkbox."
            : string.Empty;

    /// <summary>F3: next-action note when a no-op session completes — plan recorded, nothing executed. FB-14: uses the plain-language labels.</summary>
    public static string NoOpNote(SessionMode mode) =>
        $"Recorded in {Label(mode)} — nothing was executed. Switch to {Label(SessionMode.Background)} to run the plan for real.";

    /// <summary>F3: next-action note when a session fails — names the mode + endpoint and what to do. FB-14: uses the plain-language labels.</summary>
    public static string FailureNote(SessionMode mode, string? error, string endpoint)
    {
        if (LooksLikeConnectionProblem(error))
        {
            var ep = string.IsNullOrWhiteSpace(endpoint) ? "(planner endpoint not configured)" : endpoint;
            return $"Provider unreachable at {ep} \u2014 check your connection, then retry.";
        }

        var endpointText = string.IsNullOrWhiteSpace(endpoint) ? "(planner endpoint not configured)" : endpoint;
        var detail = string.IsNullOrWhiteSpace(error) ? " (no further detail recorded)" : $": {error}";
        var noOp = IsNoOp(mode) ? " The mode is plan-only, so nothing was executed either." : string.Empty;
        return $"Failed in {Label(mode)} at endpoint {endpointText}{detail}.{noOp}";
    }

    /// <summary>F3: next-action note when the session hit the 25-turn limit. FB-14: uses the plain-language labels.</summary>
    public static string MaxTurnsNote(SessionMode mode, string? error)
    {
        var hint = IsNoOp(mode)
            ? " It is plan-only, so nothing was executed anyway."
            : " The plan may have been only partially carried out.";
        var detail = string.IsNullOrWhiteSpace(error) ? string.Empty : $" ({error})";
        return $"Stopped at the 25-turn limit in {Label(mode)}.{hint}{detail}";
    }

    /// <summary>Heuristic: does this error text look like a connection/endpoint problem?</summary>
    public static bool LooksLikeConnectionProblem(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        return error.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
            || error.Contains("connection", StringComparison.OrdinalIgnoreCase)
            || error.Contains("connect", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || error.Contains("dns", StringComparison.OrdinalIgnoreCase)
            || error.Contains("refused", StringComparison.OrdinalIgnoreCase)
            || error.Contains("econnrefused", StringComparison.OrdinalIgnoreCase)
            || error.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || error.Contains("401", StringComparison.OrdinalIgnoreCase)
            || error.Contains("403", StringComparison.OrdinalIgnoreCase)
            || error.Contains("502", StringComparison.OrdinalIgnoreCase)
            || error.Contains("503", StringComparison.OrdinalIgnoreCase);
    }
}