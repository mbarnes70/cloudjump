using System.Text.Json;
using CloudJump.Mcp;
using CloudJump.Mcp.Session;

namespace CloudJump.Mcp.Server.Tools;

/// <summary>
/// MCP tool: task.status — gets the status of a running session.
///
/// Input schema:
/// {
///   "type": "object",
///   "properties": {
///     "sessionId": { "type": "string", "description": "The session ID" }
///   },
///   "required": ["sessionId"]
/// }
///
/// Output: session status with state, current step, and stop reason.
/// </summary>
public sealed class TaskStatusTool : IMcpTool
{
    private readonly McpSessionManager _manager;

    public string Name => "task.status";

    public string Description => "Gets the status of a running CloudJump session, including current state, step, and stop reason.";

    public JsonElement InputSchema { get; } = JsonDocument.Parse("""
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object",
          "properties": {
            "sessionId": {
              "type": "string",
              "description": "The session ID returned by task.start"
            }
          },
          "required": ["sessionId"]
        }
        """).RootElement.Clone();

    public TaskStatusTool(McpSessionManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        // Parse arguments
        string sessionId;
        try
        {
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return Task.FromResult(new McpToolsCallResult
                {
                    Content = new[]
                    {
                        new McpContentItem
                        {
                            Type = "text",
                            Text = "Invalid arguments: expected an object"
                        }
                    },
                    IsError = true
                });
            }

            sessionId = arguments.GetProperty("sessionId").GetString()
                ?? throw new ArgumentException("sessionId is required");
        }
        catch (Exception ex)
        {
            return Task.FromResult(new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = $"Invalid arguments: {ex.Message}"
                    }
                },
                IsError = true
            });
        }

        var status = _manager.GetStatus(sessionId);
        if (status is null)
        {
            return Task.FromResult(new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = $"Session '{sessionId}' not found"
                    }
                },
                IsError = true
            });
        }

        var result = new McpToolsCallResult
        {
            Content = new[]
            {
                new McpContentItem
                {
                    Type = "text",
                    Text = JsonSerializer.Serialize(new
                    {
                        sessionId = status.SessionId,
                        taskText = status.TaskText,
                        mode = status.Mode.ToString(),
                        state = status.State.ToString(),
                        createdAt = status.CreatedAt,
                        result = status.Result is not null ? new
                        {
                            status = status.Result.Status.ToString(),
                            error = status.Result.Error,
                            totalTurns = status.Result.TotalTurns,
                            replayLogPath = status.Result.ReplayLogPath,
                            actions = status.Result.Actions
                        } : null
                    })
                }
            }
        };
        return Task.FromResult(result);
    }
}