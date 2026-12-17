using System.Text.Json.Serialization;

namespace CloudJump.Protocol;

/// <summary>
/// Payload for decide.request events.
/// </summary>
public sealed record DecideRequestPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Decision ID.</summary>
    [JsonPropertyName("decideId")]
    public required string DecideId { get; init; }
    
    /// <summary>Question type: "speech-for-me", "step-done", "risky", "plan-stale".</summary>
    [JsonPropertyName("question")]
    public required string Question { get; init; }
    
    /// <summary>Context data for the decision.</summary>
    [JsonPropertyName("context")]
    public required System.Text.Json.Nodes.JsonObject Context { get; init; }
    
    /// <summary>Timeout in milliseconds.</summary>
    [JsonPropertyName("timeoutMs")]
    public required int TimeoutMs { get; init; }
}

/// <summary>
/// Payload for decide.response events.
/// </summary>
public sealed record DecideResponsePayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Decision ID.</summary>
    [JsonPropertyName("decideId")]
    public required string DecideId { get; init; }
    
    /// <summary>Decision result: "yes", "no", "uncertain".</summary>
    [JsonPropertyName("answer")]
    public required string Answer { get; init; }
    
    /// <summary>Confidence 0.0-1.0.</summary>
    [JsonPropertyName("confidence")]
    public required double Confidence { get; init; }
    
    /// <summary>Optional reasoning.</summary>
    [JsonPropertyName("reasoning")]
    public string? Reasoning { get; init; }
}

/// <summary>
/// Payload for mode.set events.
/// </summary>
public sealed record ModeSetPayload
{
    /// <summary>Task ID (optional for session-wide mode change).</summary>
    [JsonPropertyName("taskId")]
    public string? TaskId { get; init; }
    
    /// <summary>New mode.</summary>
    [JsonPropertyName("mode")]
    public required ProtocolMode Mode { get; init; }
    
    /// <summary>Reason for mode change.</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>
/// Payload for stop events.
/// </summary>
public sealed record StopPayload
{
    /// <summary>Task ID (optional for session-wide stop).</summary>
    [JsonPropertyName("taskId")]
    public string? TaskId { get; init; }
    
    /// <summary>Stop reason.</summary>
    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
    
    /// <summary>Whether this is an emergency stop (Esc×2).</summary>
    [JsonPropertyName("emergency")]
    public bool Emergency { get; init; }
}

/// <summary>
/// Payload for error events.
/// </summary>
public sealed record ErrorPayload
{
    /// <summary>Task ID (optional).</summary>
    [JsonPropertyName("taskId")]
    public string? TaskId { get; init; }
    
    /// <summary>Error code.</summary>
    [JsonPropertyName("code")]
    public required string Code { get; init; }
    
    /// <summary>Human-readable error message.</summary>
    [JsonPropertyName("message")]
    public required string Message { get; init; }
    
    /// <summary>Optional error details.</summary>
    [JsonPropertyName("details")]
    public System.Text.Json.Nodes.JsonObject? Details { get; init; }
    
    /// <summary>Whether this error is recoverable.</summary>
    [JsonPropertyName("recoverable")]
    public bool Recoverable { get; init; }
}

/// <summary>
/// Payload for telemetry.tick events.
/// </summary>
public sealed record TelemetryTickPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Phase name (e.g., "observation", "transport", "inference", "dispatch", "app-response", "feedback").</summary>
    [JsonPropertyName("phase")]
    public required string Phase { get; init; }
    
    /// <summary>Duration in milliseconds.</summary>
    [JsonPropertyName("durationMs")]
    public required long DurationMs { get; init; }
    
    /// <summary>Additional metrics.</summary>
    [JsonPropertyName("metrics")]
    public System.Text.Json.Nodes.JsonObject? Metrics { get; init; }
}
