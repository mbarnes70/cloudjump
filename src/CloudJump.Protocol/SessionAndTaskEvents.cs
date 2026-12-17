using System.Text.Json.Serialization;

namespace CloudJump.Protocol;

/// <summary>
/// Payload for session.hello / session.capabilities events.
/// </summary>
public sealed record SessionHelloPayload
{
    /// <summary>Protocol version string (e.g., "1.0").</summary>
    [JsonPropertyName("version")]
    public required string Version { get; init; }
    
    /// <summary>Client capabilities bitmask.</summary>
    [JsonPropertyName("capabilities")]
    public required ClientCapabilities Capabilities { get; init; }
    
    /// <summary>Client mode.</summary>
    [JsonPropertyName("mode")]
    public required ProtocolMode Mode { get; init; }
    
    /// <summary>Client application name.</summary>
    [JsonPropertyName("client")]
    public required string Client { get; init; }
    
    /// <summary>Client application version.</summary>
    [JsonPropertyName("clientVersion")]
    public required string ClientVersion { get; init; }
}

/// <summary>
/// Payload for frame.push events.
/// </summary>
public sealed record FramePushPayload
{
    /// <summary>Frame sequence number.</summary>
    [JsonPropertyName("seq")]
    public required long Seq { get; init; }
    
    /// <summary>Frame timestamp (Unix ms).</summary>
    [JsonPropertyName("ts")]
    public required long Ts { get; init; }
    
    /// <summary>Frame width in pixels.</summary>
    [JsonPropertyName("width")]
    public required int Width { get; init; }
    
    /// <summary>Frame height in pixels.</summary>
    [JsonPropertyName("height")]
    public required int Height { get; init; }
    
    /// <summary>Frame format (e.g., "jpeg", "png").</summary>
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    
    /// <summary>Frame data as base64 (for JSON transport) or reference to binary frame.</summary>
    [JsonPropertyName("data")]
    public required string Data { get; init; }
    
    /// <summary>Whether this frame is a keyframe.</summary>
    [JsonPropertyName("keyframe")]
    public required bool Keyframe { get; init; }
}

/// <summary>
/// Payload for audio.push events.
/// </summary>
public sealed record AudioPushPayload
{
    /// <summary>Audio sequence number.</summary>
    [JsonPropertyName("seq")]
    public required long Seq { get; init; }
    
    /// <summary>Audio timestamp (Unix ms).</summary>
    [JsonPropertyName("ts")]
    public required long Ts { get; init; }
    
    /// <summary>Sample rate in Hz.</summary>
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }
    
    /// <summary>Number of channels.</summary>
    [JsonPropertyName("channels")]
    public required int Channels { get; init; }
    
    /// <summary>Audio format (e.g., "pcm16", "opus").</summary>
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    
    /// <summary>Audio data as base64 (for JSON transport) or reference to binary frame.</summary>
    [JsonPropertyName("data")]
    public required string Data { get; init; }
    
    /// <summary>Duration in milliseconds.</summary>
    [JsonPropertyName("durationMs")]
    public required int DurationMs { get; init; }
}

/// <summary>
/// Payload for task.start events.
/// </summary>
public sealed record TaskStartPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Task description/text.</summary>
    [JsonPropertyName("description")]
    public required string Description { get; init; }
    
    /// <summary>Target application name or process.</summary>
    [JsonPropertyName("targetApp")]
    public required string TargetApp { get; init; }
    
    /// <summary>Initial mode for this task.</summary>
    [JsonPropertyName("mode")]
    public required ProtocolMode Mode { get; init; }
}

/// <summary>
/// Payload for task.status events.
/// </summary>
public sealed record TaskStatusPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Current status.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }
    
    /// <summary>Optional detail message.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
    
    /// <summary>Progress 0.0-1.0.</summary>
    [JsonPropertyName("progress")]
    public double? Progress { get; init; }
}

/// <summary>
/// Payload for task.done events.
/// </summary>
public sealed record TaskDonePayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Final result summary.</summary>
    [JsonPropertyName("result")]
    public required string Result { get; init; }
    
    /// <summary>Whether the task succeeded.</summary>
    [JsonPropertyName("success")]
    public required bool Success { get; init; }
    
    /// <summary>Error message if failed.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }
}
