using System.Text.Json;
using CloudJump.Mcp;
using CloudJump.Mcp.Session;

namespace CloudJump.Mcp.Server.Tools;

/// <summary>
/// MCP tool: task.stop — stops a running session via the kill-switch path.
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
/// Output: confirmation of stop on success, error if session not found.
/// </summary>
public sealed class TaskStopTool : IMcpTool
{
    private readonly McpSessionManager _manager;

    public string Name => "task.stop";

    public string Description => "Stops a running CloudJump session via the kill-switch path. Use this to halt a session that is in progress.";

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

    public TaskStopTool(McpSessionManager manager)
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

        var stopped = _manager.StopSession(sessionId);
        if (!stopped)
        {
            return Task.FromResult(new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = $"Session '{sessionId}' not found or already stopped"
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
                        sessionId,
                        stopped = true
                    })
                }
            }
        };
        return Task.FromResult(result);
    }
}