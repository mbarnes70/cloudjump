namespace CloudJump.Brain.Decider;

/// <summary>
/// The four bounded decider questions. The decider answers ONLY these —
/// open-ended generation is not part of the interface.
/// </summary>
public abstract record DeciderQuestion
{
    /// <summary>
    /// The schema name of the bounded question. Decider responses must carry
    /// a matching <c>"type"</c> discriminator in their JSON; anything else is
    /// a protocol violation and is rejected.
    /// </summary>
    public abstract string SchemaName { get; }

    /// <summary>
    /// Renders the question as a compact JSON payload for inclusion in the
    /// model prompt (no keys/secrets — question payloads are user-visible text).
    /// </summary>
    public abstract string ToPromptJson();
}

/// <summary>
/// Bounded question 1: is this speech for me?
/// <para>
/// Input: a (partial) STT transcript, the configured wake word, and whether
/// the user is currently in a PTT / active-listening session.
/// </para>
/// </summary>
public sealed record SpeechForMeQuestion(string? Transcript, string WakeWord, bool InActiveSession) : DeciderQuestion
{
    /// <summary>Schema name for this question.</summary>
    public override string SchemaName => "speech_for_me";

    /// <summary>Renders the question as compact JSON for the model prompt.</summary>
    public override string ToPromptJson() =>
        $"{{\"transcript\":{JsonStringOrNull(Transcript)},\"wake_word\":{JsonString(WakeWord)},\"in_active_session\":{(InActiveSession ? "true" : "false")}}}";

    private static string JsonString(string s)
    {
        var escaped = s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"\"{escaped}\"";
    }

    private static string JsonStringOrNull(string? s) => s == null ? "null" : JsonString(s);
}

/// <summary>
/// Bounded question 2: is this step done?
/// <para>
/// Input: the step description and what happened since it started
/// (UIA delta summary, tool result, or observation text).
/// </para>
/// </summary>
public sealed record StepDoneQuestion(string StepDescription, string? Observation) : DeciderQuestion
{
    /// <summary>Schema name for this question.</summary>
    public override string SchemaName => "step_done";

    /// <summary>Renders the question as compact JSON for the model prompt.</summary>
    public override string ToPromptJson()
    {
        var escaped = StepDescription.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var obsJson = Observation == null
            ? "null"
            : $"\"{Observation.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
        return $"{{\"step\":\"{escaped}\",\"observation\":{obsJson}}}";
    }
}

/// <summary>
/// Bounded question 3: is this step risky?
/// <para>
/// The safety floor: the heuristic decider answers this question even when
/// every model is down, so the safety gate never depends on model
/// availability (DESIGN §9 — a decider may only *add* caution).
/// </para>
/// </summary>
public sealed record RiskyQuestion(string StepDescription, string? Context) : DeciderQuestion
{
    /// <summary>Schema name for this question.</summary>
    public override string SchemaName => "is_risky";

    /// <summary>Renders the question as compact JSON for the model prompt.</summary>
    public override string ToPromptJson()
    {
        var escaped = StepDescription.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var ctxJson = Context == null
            ? "null"
            : $"\"{Context.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
        return $"{{\"step\":\"{escaped}\",\"context\":{ctxJson}}}";
    }
}

/// <summary>
/// Bounded question 4: is this plan stale?
/// <para>
/// Input: the plan, when it was last verified against the screen, and how
/// long ago that was. A plan goes stale when the screen state it was
/// verified against no longer holds (modal dialog opened, focus moved, etc.).
/// </para>
/// </summary>
public sealed record PlanStaleQuestion(string PlanSummary, int? SecondsSinceLastVerification, string? ScreenDelta) : DeciderQuestion
{
    /// <summary>Schema name for this question.</summary>
    public override string SchemaName => "plan_stale";

    /// <summary>Renders the question as compact JSON for the model prompt.</summary>
    public override string ToPromptJson()
    {
        var escaped = PlanSummary.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var secsJson = SecondsSinceLastVerification.HasValue ? SecondsSinceLastVerification.Value.ToString() : "null";
        var deltaJson = ScreenDelta == null
            ? "null"
            : $"\"{ScreenDelta.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
        return $"{{\"plan_summary\":\"{escaped}\",\"seconds_since_last_verification\":{secsJson},\"screen_delta\":{deltaJson}}}";
    }
}
