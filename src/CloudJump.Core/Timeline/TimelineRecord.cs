using System.Text.Json.Serialization;

namespace CloudJump.Core.Timeline;

/// <summary>
/// One step in the task timeline with six-clock timing.
/// Clocks: observation, transport, inference, dispatch, appResponse, feedback.
/// All clock timestamps are nullable (ms since step start or epoch, context-dependent).
/// </summary>
public record TimelineRecord
{
    [JsonPropertyName("step_index")]
    public required int StepIndex { get; init; }

    [JsonPropertyName("observation_ms")]
    public long? ObservationMs { get; init; }

    [JsonPropertyName("transport_ms")]
    public long? TransportMs { get; init; }

    [JsonPropertyName("inference_ms")]
    public long? InferenceMs { get; init; }

    [JsonPropertyName("dispatch_ms")]
    public long? DispatchMs { get; init; }

    [JsonPropertyName("app_response_ms")]
    public long? AppResponseMs { get; init; }

    [JsonPropertyName("feedback_ms")]
    public long? FeedbackMs { get; init; }

    [JsonPropertyName("status")]
    public required StepStatus Status { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StepStatus
{
    InProgress,
    Completed,
    Failed,
    Skipped
}