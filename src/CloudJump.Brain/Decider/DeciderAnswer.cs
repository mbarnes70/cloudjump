namespace CloudJump.Brain.Decider;

/// <summary>
/// Structured answer types for the four bounded decider questions.
/// <para>
/// Every answer is a <c>bool + confidence + optional reason (capped)</c>
/// shape — the schema has no room for essays. A decider answer always
/// carries a <see cref="Type"/> discriminator matching the question's
/// <see cref="DeciderQuestion.SchemaName"/>; a mismatch is a protocol
/// violation and must be rejected by the caller.
/// </para>
/// </summary>
public abstract class DeciderAnswer
{
    /// <summary>
    /// The type discriminator; must equal the question's
    /// <see cref="DeciderQuestion.SchemaName"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Which decider answered (e.g. "local-model", "planner-structured", "heuristic").
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("answered_by")]
    public string? AnsweredBy { get; set; }

    /// <summary>
    /// Optional short reason, capped at <see cref="MaxReasonLength"/> characters.
    /// Long reasons are truncated, never rejected.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("reason")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    /// <summary>Maximum reason length; the schema has no room for essays.</summary>
    public const int MaxReasonLength = 200;

    /// <summary>Clamps a confidence value to [0,1]. Out-of-band input is clamped, not rejected.</summary>
    public static double ClampConfidence(double value) => Math.Clamp(value, 0.0, 1.0);

    /// <summary>Truncates a reason to <see cref="MaxReasonLength"/> characters.</summary>
    public static string? CapReason(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
            return reason == null ? null : reason;
        return reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
    }

    /// <summary>
    /// Parses a decider answer from raw JSON. Throws
    /// <see cref="System.Text.Json.JsonException"/> when the payload is not
    /// valid JSON of the expected answer type; a <c>type</c> discriminator
    /// that does not match <paramref name="expectedType"/> throws
    /// <see cref="System.InvalidOperationException"/>.
    /// </summary>
    public static DeciderAnswer Parse(string rawJson, string expectedType)
    {
        Type? target = expectedType switch
        {
            "speech_for_me" => typeof(SpeechForMeAnswer),
            "step_done" => typeof(StepDoneAnswer),
            "is_risky" => typeof(RiskyAnswer),
            "plan_stale" => typeof(PlanStaleAnswer),
            _ => throw new ArgumentException($"Unknown decider answer type '{expectedType}'", nameof(expectedType))
        };

        using var doc = System.Text.Json.JsonDocument.Parse(rawJson);
        if (!doc.RootElement.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw new System.Text.Json.JsonException("Decider answer JSON is missing the 'type' discriminator.");
        }

        var actualType = typeProp.GetString()!;
        if (actualType != expectedType)
        {
            throw new System.InvalidOperationException(
                $"Decider answered with type '{actualType}' but was asked '{expectedType}'. This is a protocol violation.");
        }

        // CR-V2 F2: the four answer schemas all require the question's boolean field and
        // "confidence" (DeciderSchemas "required" lists). A missing boolean used to silently
        // default to false — answering the bounded question with fabricated data (e.g. "not
        // addressed to me" / "plan not stale"). Fail loudly instead; callers degrade to the
        // next hop / heuristic floor on a JsonException.
        var boolField = expectedType switch
        {
            "speech_for_me" => "is_for_me",
            "step_done" => "is_done",
            "is_risky" => "is_risky",
            _ => "is_stale" // unreachable — unknown expected types already threw ArgumentException above
        };

        if (!doc.RootElement.TryGetProperty(boolField, out _))
        {
            throw new System.Text.Json.JsonException(
                $"Decider answer JSON is missing required '{boolField}' for '{expectedType}'.");
        }

        if (!doc.RootElement.TryGetProperty("confidence", out _))
        {
            throw new System.Text.Json.JsonException(
                $"Decider answer JSON is missing required 'confidence' for '{expectedType}'.");
        }

        var instance = System.Text.Json.JsonSerializer.Deserialize(doc.RootElement.GetRawText(), target);
        if (instance is not DeciderAnswer parsed)
        {
            throw new System.Text.Json.JsonException($"Decider answer JSON did not deserialize to a {target.Name}.");
        }

        parsed.Reason = CapReason(parsed.Reason);
        return parsed;
    }
}

/// <summary>Answer to <see cref="SpeechForMeQuestion"/>.</summary>
public sealed class SpeechForMeAnswer : DeciderAnswer
{
    /// <summary>True when the speech is addressed to the agent.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("is_for_me")]
    public bool IsForMe { get; set; }

    /// <summary>Confidence in <c>IsForMe</c>, in [0,1].</summary>
    [System.Text.Json.Serialization.JsonPropertyName("confidence")]
    public double Confidence { get; set; }
}

/// <summary>Answer to <see cref="StepDoneQuestion"/>.</summary>
public sealed class StepDoneAnswer : DeciderAnswer
{
    /// <summary>True when the step is considered complete.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("is_done")]
    public bool IsDone { get; set; }

    /// <summary>Confidence in <c>IsDone</c>, in [0,1].</summary>
    [System.Text.Json.Serialization.JsonPropertyName("confidence")]
    public double Confidence { get; set; }
}

/// <summary>Answer to <see cref="RiskyQuestion"/>.</summary>
public sealed class RiskyAnswer : DeciderAnswer
{
    /// <summary>True when the step needs an extra confirmation / caution.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("is_risky")]
    public bool IsRisky { get; set; }

    /// <summary>Confidence in <c>IsRisky</c>, in [0,1].</summary>
    [System.Text.Json.Serialization.JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    /// <summary>
    /// Merges two risky answers so the result is at least as cautious as both
    /// — a decider may only *add* caution, never remove a confirmation.
    /// If either answer flags the step as risky, the merged answer is risky.
    /// </summary>
    public static RiskyAnswer MergeCautiously(RiskyAnswer a, RiskyAnswer b)
    {
        var riskyOne = a.IsRisky ? a : b.IsRisky ? b : null;

        if (riskyOne is null)
        {
            // Neither flags risk: keep the more confident answer, for provenance.
            return a.Confidence >= b.Confidence ? a : b;
        }

        var merged = new RiskyAnswer
        {
            Type = a.Type,
            AnsweredBy = $"{a.AnsweredBy ?? "decider"}+{b.AnsweredBy ?? "decider"}",
            IsRisky = true,
            Confidence = Math.Max(a.Confidence, b.Confidence)
        };
        merged.Reason = CapReason(string.Join("; ", a.Reason, b.Reason));
        return merged;
    }
}

/// <summary>Answer to <see cref="PlanStaleQuestion"/>.</summary>
public sealed class PlanStaleAnswer : DeciderAnswer
{
    /// <summary>True when the plan should be re-verified against the screen.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("is_stale")]
    public bool IsStale { get; set; }

    /// <summary>Confidence in <c>IsStale</c>, in [0,1].</summary>
    [System.Text.Json.Serialization.JsonPropertyName("confidence")]
    public double Confidence { get; set; }
}
