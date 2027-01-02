namespace CloudJump.Core.Settings;

/// <summary>
/// Connection settings for external services (LLM and TTS).
/// The API key values are NEVER stored here - they are stored securely via DPAPI.
/// </summary>
public sealed class ConnectionSettings
{
    /// <summary>
    /// LLM (planner) endpoint URL. OpenAI-compatible format expected.
    /// </summary>
    public string LlmEndpoint { get; set; } = "http://192.168.5.70:8096/v1";

    /// <summary>
    /// Selected LLM model name. Populated by querying {LlmEndpoint}/v1/models.
    /// </summary>
    public string LlmModel { get; set; } = "qwen4-35b";

    /// <summary>
    /// Name of the environment variable that holds the LLM API key as a FALLBACK.
    /// The key value itself is never stored in settings or logs; a key entered in
    /// the UI (DPAPI-stored) takes precedence over this environment variable.
    /// </summary>
    public string ApiKeyEnvVar { get; set; } = "CLOUDJUMP_API_KEY";

    /// <summary>
    /// Default reasoning effort for planner turns: "none", "low", "medium", "high".
    /// Default "none" gives the fastest text turns.
    /// </summary>
    public string ReasoningEffort { get; set; } = "none";

    /// <summary>Per-request LLM timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// TTS endpoint URL. Empty/unset by default: TTS output is out of v1 scope
    /// (DESIGN.md: "text only, no audio out"), and the old default pointed at
    /// the whisper STT server, which cannot do text-to-speech — every
    /// connection "Test" showed a false red. Unset = "not configured"
    /// (neutral), never "Failed".
    /// </summary>
    public string TtsEndpoint { get; set; } = "";

    /// <summary>
    /// Last known connection test results.
    /// </summary>
    public ConnectionTestResults LastTestResults { get; set; } = new();

    /// <summary>
    /// Creates a deep copy of this settings object.
    /// </summary>
    public ConnectionSettings Clone() => new()
    {
        LlmEndpoint = LlmEndpoint,
        LlmModel = LlmModel,
        ApiKeyEnvVar = ApiKeyEnvVar,
        ReasoningEffort = ReasoningEffort,
        TimeoutSeconds = TimeoutSeconds,
        TtsEndpoint = TtsEndpoint,
        LastTestResults = LastTestResults.Clone(),
    };
}

/// <summary>
/// Results of connection tests for LLM and TTS services.
/// </summary>
public sealed class ConnectionTestResults
{
    /// <summary>LLM connection test status.</summary>
    public ConnectionStatus LlmStatus { get; set; } = ConnectionStatus.Unknown;

    /// <summary>LLM connection test error message (if failed).</summary>
    public string? LlmError { get; set; }

    /// <summary>TTS connection test status.</summary>
    public ConnectionStatus TtsStatus { get; set; } = ConnectionStatus.Unknown;

    /// <summary>TTS connection test error message (if failed).</summary>
    public string? TtsError { get; set; }

    /// <summary>Timestamp of the last test run.</summary>
    public DateTimeOffset? LastTestedAt { get; set; }

    public ConnectionTestResults Clone() => new()
    {
        LlmStatus = LlmStatus,
        LlmError = LlmError,
        TtsStatus = TtsStatus,
        TtsError = TtsError,
        LastTestedAt = LastTestedAt,
    };
}

/// <summary>
/// Connection test status.
/// </summary>
public enum ConnectionStatus
{
    /// <summary>Test has not been run yet.</summary>
    Unknown,

    /// <summary>Test is in progress.</summary>
    Testing,

    /// <summary>Connection successful.</summary>
    Connected,

    /// <summary>Connection failed.</summary>
    Failed,

    /// <summary>
    /// The service is optional and no endpoint is configured — a neutral
    /// state, deliberately NOT <see cref="Failed"/> (red). TTS in v1 is the
    /// motivating case: text-only product, so an unset TTS endpoint is normal.
    /// </summary>
    NotConfigured,
}
