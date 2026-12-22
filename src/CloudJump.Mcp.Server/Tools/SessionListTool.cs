using System.Text.Json;
using CloudJump.Mcp;
using CloudJump.Mcp.Session;

namespace CloudJump.Mcp.Server.Tools;

/// <summary>
/// MCP tool: session.list — lists all active sessions.
///
/// Input schema:
/// {
///   "type": "object"
/// }
///
/// Output: list of active sessions with their current state.
/// </summary>
public sealed class SessionListTool : IMcpTool
{
    private readonly McpSessionManager _manager;

    public string Name => "session.list";

    public string Description => "Lists all active CloudJump sessions with their current state.";

    public JsonElement InputSchema { get; } = JsonDocument.Parse("""
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object"
        }
        """).RootElement.Clone();

    public SessionListTool(McpSessionManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var list = _manager.ListSessions();
        var result = new McpToolsCallResult
        {
            Content = new[]
            {
                new McpContentItem
                {
                    Type = "text",
                    Text = JsonSerializer.Serialize(new
                    {
                        count = list.Sessions.Length,
                        sessions = list.Sessions.Select(s => new
                        {
                            sessionId = s.SessionId,
                            taskText = s.TaskText,
                            mode = s.Mode.ToString(),
                            state = s.State.ToString(),
                            createdAt = s.CreatedAt
                        })
                    })
                }
            }
        };
        return Task.FromResult(result);
    }
}