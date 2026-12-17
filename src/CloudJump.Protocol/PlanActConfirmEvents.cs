using System.Text.Json.Serialization;

namespace CloudJump.Protocol;

/// <summary>
/// Payload for plan.line events.
/// </summary>
public sealed record PlanLinePayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Line number in the plan.</summary>
    [JsonPropertyName("line")]
    public required int Line { get; init; }
    
    /// <summary>Plan step text.</summary>
    [JsonPropertyName("text")]
    public required string Text { get; init; }
    
    /// <summary>Optional element reference (e.g., "#42").</summary>
    [JsonPropertyName("elementRef")]
    public string? ElementRef { get; init; }
}

/// <summary>
/// Payload for tool.call events.
/// </summary>
public sealed record ToolCallPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Tool call ID.</summary>
    [JsonPropertyName("callId")]
    public required string CallId { get; init; }
    
    /// <summary>Tool name (e.g., "click", "type", "press", "scroll", "drag", "open", "wait", "inspect", "done").</summary>
    [JsonPropertyName("tool")]
    public required string Tool { get; init; }
    
    /// <summary>Tool arguments as JSON object.</summary>
    [JsonPropertyName("arguments")]
    public required System.Text.Json.Nodes.JsonObject Arguments { get; init; }
}

/// <summary>
/// Payload for act.request events.
/// </summary>
public sealed record ActRequestPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Action ID.</summary>
    [JsonPropertyName("actionId")]
    public required string ActionId { get; init; }
    
    /// <summary>Action type.</summary>
    [JsonPropertyName("action")]
    public required string Action { get; init; }
    
    /// <summary>Action parameters.</summary>
    [JsonPropertyName("parameters")]
    public required System.Text.Json.Nodes.JsonObject Parameters { get; init; }
    
    /// <summary>Target element reference.</summary>
    [JsonPropertyName("elementRef")]
    public string? ElementRef { get; init; }
}

/// <summary>
/// Payload for act.result events.
/// </summary>
public sealed record ActResultPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Action ID.</summary>
    [JsonPropertyName("actionId")]
    public required string ActionId { get; init; }
    
    /// <summary>Whether the action succeeded.</summary>
    [JsonPropertyName("success")]
    public required bool Success { get; init; }
    
    /// <summary>Result data.</summary>
    [JsonPropertyName("result")]
    public System.Text.Json.Nodes.JsonObject? Result { get; init; }
    
    /// <summary>Error message if failed.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }
    
    /// <summary>Execution time in milliseconds.</summary>
    [JsonPropertyName("durationMs")]
    public required long DurationMs { get; init; }
}

/// <summary>
/// Payload for confirm.request events.
/// </summary>
public sealed record ConfirmRequestPayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Confirmation ID.</summary>
    [JsonPropertyName("confirmId")]
    public required string ConfirmId { get; init; }
    
    /// <summary>Confirmation kind (e.g., "send", "delete", "pay", "credentials").</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }
    
    /// <summary>Human-readable prompt.</summary>
    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }
    
    /// <summary>Timeout in milliseconds (0 = no timeout).</summary>
    [JsonPropertyName("timeoutMs")]
    public int TimeoutMs { get; init; }
    
    /// <summary>Additional context data.</summary>
    [JsonPropertyName("context")]
    public System.Text.Json.Nodes.JsonObject? Context { get; init; }
}

/// <summary>
/// Payload for confirm.response events.
/// </summary>
public sealed record ConfirmResponsePayload
{
    /// <summary>Task ID.</summary>
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    
    /// <summary>Confirmation ID.</summary>
    [JsonPropertyName("confirmId")]
    public required string ConfirmId { get; init; }
    
    /// <summary>User response: "allow", "deny", "timeout".</summary>
    [JsonPropertyName("response")]
    public required string Response { get; init; }
}
