using System.Text.Json.Nodes;

namespace CloudJump.Brain.Planner;

public sealed class RecordingDryRunExecutor : IDryRunExecutor
{
    private readonly List<DryRunAction> _actions = [];
    private long _lastTimestampMs;

    public Task<DryRunAction> ExecuteAsync(int turnNumber, string callId, string toolName, JsonObject arguments, string? elementRef, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _lastTimestampMs = timestamp;
        var action = new DryRunAction { TurnNumber = turnNumber, ActionType = toolName, Parameters = arguments, ElementRef = elementRef, TimestampMs = timestamp, CallId = callId };
        _actions.Add(action);
        return Task.FromResult(action);
    }

    public IReadOnlyList<DryRunAction> GetRecordedActions() => _actions.AsReadOnly();
    public void Clear() { _actions.Clear(); _lastTimestampMs = 0; }
}