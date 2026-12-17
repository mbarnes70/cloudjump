namespace CloudJump.Core.Settings;

/// <summary>
/// Provider settings for the planner LLM endpoint. The API key is NEVER stored;
/// only the name of the environment variable that holds it.
/// </summary>
public sealed class ProviderSettings
{
    /// <summary>Base endpoint URL of the OpenAI-compatible server.</summary>
    public string BaseUrl { get; set; } = "http://192.168.5.70:8096/v1";

    /// <summary>Model name to use for planning.</summary>
    public string Model { get; set; } = "qwen4-35b";

    /// <summary>
    /// Name of the environment variable that holds the API key. The value of the
    /// key is never stored in settings or logs.
    /// </summary>
    public string ApiKeyEnvVar { get; set; } = "CLOUDJUMP_API_KEY";

    /// <summary>
    /// Default reasoning effort for planner turns: "none", "low", "medium", "high".
    /// Default "none" gives the fastest text turns.
    /// </summary>
    public string ReasoningEffort { get; set; } = "none";

    /// <summary>Per-request timeout.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    public ProviderSettings Clone() => new()
    {
        BaseUrl = BaseUrl,
        Model = Model,
        ApiKeyEnvVar = ApiKeyEnvVar,
        ReasoningEffort = ReasoningEffort,
        TimeoutSeconds = TimeoutSeconds,
    };
}
