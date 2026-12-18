using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CloudJump.Brain.Planner;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SessionStartEvent), "session_start")]
[JsonDerivedType(typeof(SessionEndEvent), "session_end")]
[JsonDerivedType(typeof(TurnRequestEvent), "turn_request")]
[JsonDerivedType(typeof(ToolCallEvent), "tool_call")]
[JsonDerivedType(typeof(DryRunActionEvent), "dry_run_action")]
[JsonDerivedType(typeof(DoneEvent), "done")]
[JsonDerivedType(typeof(TelemetryTickEvent), "telemetry_tick")]
public abstract record ReplayEvent
{
    public required long TimestampMs { get; init; }
    public required int TurnNumber { get; init; }
}

public sealed record SessionStartEvent : ReplayEvent
{
    public required string TaskText { get; init; }
    public required string Mode { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required int MaxTurns { get; init; }
}

public sealed record SessionEndEvent : ReplayEvent
{
    public required SessionStatus Status { get; init; }
    public string? Error { get; init; }
    public required int TotalTurns { get; init; }
}

/// <summary>One planner turn's request (prompts redacted/abbreviated as needed).</summary>
public sealed record TurnRequestEvent : ReplayEvent
{
    public required string Model { get; init; }
    public required string ReasoningEffort { get; init; }
    public required double Temperature { get; init; }
    public required int MaxTokens { get; init; }
    public required int MessageCount { get; init; }
    public required string UserPromptPreview { get; init; }
}

public sealed record ToolCallEvent : ReplayEvent
{
    public required string CallId { get; init; }
    public required string ToolName { get; init; }
    public required string ArgumentsJson { get; init; }
}

public sealed record DryRunActionEvent : ReplayEvent
{
    public required string CallId { get; init; }
    public required string ActionType { get; init; }
    public required string ArgumentsJson { get; init; }
    public string? ElementRef { get; init; }
}

public sealed record DoneEvent : ReplayEvent
{
    public required string Summary { get; init; }
    public required bool Success { get; init; }
}

/// <summary>Six-clock telemetry per action: enqueue/start/first-token/last-token/dispatch/complete (0 where N/A).</summary>
public sealed record TelemetryTickEvent : ReplayEvent
{
    public required string CallId { get; init; }
    public required long EnqueueMs { get; init; }
    public required long StartMs { get; init; }
    public required long FirstTokenMs { get; init; }
    public required long LastTokenMs { get; init; }
    public required long DispatchMs { get; init; }
    public required long CompleteMs { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionStatus { Completed, Failed, MaxTurnsExceeded, Cancelled }