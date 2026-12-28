using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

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
/// Shared compact-JSON serializer for the bounded decider questions
/// (CJ-CR-3). All escaping is delegated to System.Text.Json so payloads
/// containing newlines, tabs, quotes, backslash paths, or control characters
/// (U+0000-U+001F) always produce valid JSON. Key order follows insertion
/// order, matching the pre-fix hand-rolled output for inputs it handled.
/// </summary>
internal static class DeciderPromptJson
{
    // Minimal RFC 8259 escaping: quotes render as \" and backslashes as \\
    // (byte-identical to the pre-fix hand-rolled output), while control
    // characters U+0000-U+001F — which the old code left raw, producing
    // invalid JSON — are escaped as \uXXXX. Non-ASCII passes through as
    // UTF-8, also matching the old behavior. The default encoder AND
    // JavaScriptEncoder.Create(UnicodeRanges.All) both emit \u0022 for
    // quotes and HTML-escape more aggressively, which would change the
    // prompt shape for inputs that were already valid (CJ-CR-3 REDO probe).
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Serializes an ordered property list as compact JSON.</summary>
    public static string Serialize(params (string Key, JsonNode? Value)[] properties)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in properties)
        {
            obj[key] = value;
        }

        return JsonSerializer.Serialize(obj, SerializerOptions);
    }

    /// <summary>A string property value, or JSON null when <paramref name="s"/> is null.</summary>
    public static JsonNode? StringOrNull(string? s) => s is null ? null : JsonValue.Create(s);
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
    public override string ToPromptJson() => DeciderPromptJson.Serialize(
        ("transcript", DeciderPromptJson.StringOrNull(Transcript)),
        ("wake_word", JsonValue.Create(WakeWord)),
        ("in_active_session", JsonValue.Create(InActiveSession)));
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
    public override string ToPromptJson() => DeciderPromptJson.Serialize(
        ("step", JsonValue.Create(StepDescription)),
        ("observation", DeciderPromptJson.StringOrNull(Observation)));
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
    public override string ToPromptJson() => DeciderPromptJson.Serialize(
        ("step", JsonValue.Create(StepDescription)),
        ("context", DeciderPromptJson.StringOrNull(Context)));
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
    public override string ToPromptJson() => DeciderPromptJson.Serialize(
        ("plan_summary", JsonValue.Create(PlanSummary)),
        ("seconds_since_last_verification", SecondsSinceLastVerification.HasValue
            ? JsonValue.Create(SecondsSinceLastVerification.Value)
            : null),
        ("screen_delta", DeciderPromptJson.StringOrNull(ScreenDelta)));
}
