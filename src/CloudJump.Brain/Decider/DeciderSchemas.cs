namespace CloudJump.Brain.Decider;

/// <summary>
/// Prompt and JSON-schema building shared by the model-backed deciders
/// (<see cref="LocalModelDecider"/> and <see cref="PlannerStructuredDecider"/>).
/// The schemas are the "no room for essays" constraint: a single JSON object
/// with a bool, a 0–1 confidence, and an optional reason capped at
/// <see cref="DeciderAnswer.MaxReasonLength"/> characters.
/// </summary>
internal static class DeciderSchemas
{
    /// <summary>The system prompt for decider requests.</summary>
    internal const string SystemPrompt =
        "You are the bounded decision layer of a desktop-automation agent. " +
        "Answer ONLY the single bounded question in the user message. " +
        "Respond with exactly one JSON object and nothing else (no prose, no markdown). " +
        "The object must carry the required \"type\" discriminator, a boolean field, " +
        "\"confidence\" as a number between 0 and 1, and an optional \"reason\" of at most 200 characters.";

    private const string SpeechForMe =
        """
        {"type":"object","properties":{"type":{"const":"speech_for_me"},"is_for_me":{"type":"boolean"},"confidence":{"type":"number","minimum":0,"maximum":1},"reason":{"type":["string","null"],"maxLength":200}},"required":["type","is_for_me","confidence"],"additionalProperties":false}
        """;

    private const string StepDone =
        """
        {"type":"object","properties":{"type":{"const":"step_done"},"is_done":{"type":"boolean"},"confidence":{"type":"number","minimum":0,"maximum":1},"reason":{"type":["string","null"],"maxLength":200}},"required":["type","is_done","confidence"],"additionalProperties":false}
        """;

    private const string IsRisky =
        """
        {"type":"object","properties":{"type":{"const":"is_risky"},"is_risky":{"type":"boolean"},"confidence":{"type":"number","minimum":0,"maximum":1},"reason":{"type":["string","null"],"maxLength":200}},"required":["type","is_risky","confidence"],"additionalProperties":false}
        """;

    private const string PlanStale =
        """
        {"type":"object","properties":{"type":{"const":"plan_stale"},"is_stale":{"type":"boolean"},"confidence":{"type":"number","minimum":0,"maximum":1},"reason":{"type":["string","null"],"maxLength":200}},"required":["type","is_stale","confidence"],"additionalProperties":false}
        """;

    /// <summary>
    /// The JSON schema that constrains the answer to a given bounded question.
    /// </summary>
    public static string For(DeciderQuestion question) => question.SchemaName switch
    {
        "speech_for_me" => SpeechForMe,
        "step_done" => StepDone,
        "is_risky" => IsRisky,
        "plan_stale" => PlanStale,
        _ => throw new ArgumentException($"Unknown decider question type '{question.SchemaName}'.", nameof(question))
    };

    /// <summary>
    /// Builds the decider user prompt: question payload + answer schema.
    /// </summary>
    internal static string BuildUserPrompt(DeciderQuestion question) =>
        $"Bounded question:\n{question.ToPromptJson()}\n\n" +
        $"Your answer must be a single JSON object conforming to this schema:\n{For(question)}";

    /// <summary>
    /// Builds a <see cref="PlannerRequest"/> carrying the JSON schema as a
    /// <c>response_format</c> constraint (OpenAI-compatible wire).
    /// </summary>
    internal static PlannerRequest BuildRequest(
        DeciderQuestion question,
        string model,
        double temperature = 0.0,
        int maxTokens = 512)
    {
        var messages = new[]
        {
            ChatMessage.System(SystemPrompt),
            ChatMessage.User(BuildUserPrompt(question))
        };
        return new PlannerRequest(
            messages: messages,
            model: model,
            reasoningEffort: "none",
            temperature: temperature,
            maxTokens: maxTokens,
            jsonSchema: For(question));
    }
}
