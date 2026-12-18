using System.Text.Json.Nodes;

namespace CloudJump.Brain.Planner;

public sealed record DryRunAction
{
    public required int TurnNumber { get; init; }
    public required string ActionType { get; init; }
    public required JsonObject Parameters { get; init; }
    public required string? ElementRef { get; init; }
    public required long TimestampMs { get; init; }
    public required string CallId { get; init; }
}

public interface IDryRunExecutor
{
    Task<DryRunAction> ExecuteAsync(int turnNumber, string callId, string toolName, JsonObject arguments, string? elementRef, CancellationToken ct);
    IReadOnlyList<DryRunAction> GetRecordedActions();
    void Clear();
}