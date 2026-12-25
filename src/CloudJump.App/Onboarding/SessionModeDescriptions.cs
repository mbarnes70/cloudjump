using CloudJump.Core.Settings;

namespace CloudJump.App.Onboarding;

/// <summary>
/// FB-18 (F1/F2): the single source of the honest, user-facing words for each
/// session mode, plus the "next action" notes shown when a no-op or failed
/// turn lands. Pure string helpers (no executor logic) so the first-run
/// onboarding dialog and the main-window mode indicator always use the same
/// wording. The <see cref="ModeSettings.DefaultMode"/> default is
/// <see cref="SessionMode.DryRun"/> — plan-only, executes nothing.
/// </summary>
public static class SessionModeDescriptions
{
    /// <summary>Plain-language "what this mode does" — surfaced in onboarding (F1).</summary>
    public static string Describe(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => "DryRun (the default) — plans the steps and records them, but executes NOTHING on your machine.",
        SessionMode.Guide => "Guide — narrates each step and what it will do; still executes nothing.",
        SessionMode.Background => "Background — executes the plan through UIA (accessibility) inside the target app; your pointer never moves.",
        SessionMode.Drive => "Drive — executes the plan with real mouse and keyboard input; requires an explicit opt-in.",
        _ => mode.ToString(),
    };

    /// <summary>Short always-on label for the main-window mode indicator (F2).</summary>
    public static string Indicator(SessionMode mode) => mode switch
    {
        SessionMode.DryRun => "DryRun — plan-only, nothing executed",
        SessionMode.Guide => "Guide — explain-only, nothing executed",
        SessionMode.Background => "Background — executes via UIA",
        SessionMode.Drive => "Drive — real input (opt-in)",
        _ => mode.ToString(),
    };

    /// <summary>A no-op mode records/plans but never sends input to your apps.</summary>
    public static bool IsNoOp(SessionMode mode) => mode is SessionMode.DryRun or SessionMode.Guide;

    /// <summary>F2: how a user in a no-op mode switches to one that actually executes.</summary>
    public static string SwitchHint(SessionMode mode) =>
        IsNoOp(mode)
            ? "To make CloudJump actually act, open Settings \u2192 Session Mode and choose Background (or Drive with opt-in)."
            : string.Empty;

    /// <summary>F3: next-action note when a no-op session completes — plan recorded, nothing executed.</summary>
    public static string NoOpNote(SessionMode mode) =>
        $"Recorded in {mode} (plan-only) \u2014 nothing was executed. Switch to Background to run the plan for real.";

    /// <summary>F3: next-action note when a session fails — names the mode + endpoint and what to do.</summary>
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
        return $"Failed in {mode} at endpoint {endpointText}{detail}.{noOp}";
    }

    /// <summary>F3: next-action note when the session hit the 25-turn limit.</summary>
    public static string MaxTurnsNote(SessionMode mode, string? error)
    {
        var hint = IsNoOp(mode)
            ? " It is plan-only, so nothing was executed anyway."
            : " The plan may have been only partially carried out.";
        var detail = string.IsNullOrWhiteSpace(error) ? string.Empty : $" ({error})";
        return $"Stopped at the 25-turn limit in {mode}.{hint}{detail}";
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
