using System.Text.Json;
using CloudJump.Core.Settings;
using CloudJump.Mcp;
using CloudJump.Mcp.Session;

namespace CloudJump.Mcp.Server.Tools;

/// <summary>
/// MCP tool: task.start — starts a new CloudJump session.
///
/// Input schema:
/// {
///   "type": "object",
///   "properties": {
///     "taskText": { "type": "string", "description": "The task to execute" },
///     "mode": { "type": "string", "enum": ["dry-run", "background"], "description": "Session mode" }
///   },
///   "required": ["taskText", "mode"]
/// }
///
/// Output: session ID on success, error on failure.
/// Drive mode is NOT supported in v1.0 (safety boundary).
/// </summary>
public sealed class TaskStartTool : IMcpTool
{
    private readonly McpSessionManager _manager;

    public string Name => "task.start";

    public string Description => "Starts a new CloudJump session. Modes: dry-run (recording only) or background (real UIA execution). Drive mode is not supported in v1.0.";

    public JsonElement InputSchema { get; } = JsonDocument.Parse("""
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object",
          "properties": {
            "taskText": {
              "type": "string",
              "description": "The task to execute, e.g. 'Open Notepad and type hello'"
            },
            "mode": {
              "type": "string",
              "enum": ["dry-run", "background"],
              "description": "Session mode: dry-run (recording only) or background (real UIA execution). Drive mode is not supported in v1.0."
            },
            "target": {
              "type": "string",
              "description": "Optional target window: a decimal HWND or a process name (e.g. 'notepad'). Resolved once at session start and pinned; when omitted, the foreground window at session start is used. CJ-P2-16."
            }
          },
          "required": ["taskText", "mode"]
        }
        """).RootElement.Clone();

    public TaskStartTool(McpSessionManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        // Parse arguments
        string taskText;
        string mode;
        string? target = null; // CJ-P2-16: optional explicit target (HWND or process name)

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

            taskText = arguments.GetProperty("taskText").GetString()
                ?? throw new ArgumentException("taskText is required");
            mode = arguments.GetProperty("mode").GetString()
                ?? throw new ArgumentException("mode is required");
            if (arguments.TryGetProperty("target", out var targetEl) &&
                targetEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(targetEl.GetString()))
            {
                target = targetEl.GetString();
            }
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

        // Map mode string to enum
        SessionMode sessionMode;
        try
        {
            sessionMode = mode.ToLowerInvariant() switch
            {
                "dry-run" or "dryrun" => SessionMode.DryRun,
                "background" => SessionMode.Background,
                "drive" => throw new ArgumentException("Drive mode is not supported over MCP in v1.0 (safety boundary). Use dry-run or background mode."),
                "guide" => throw new ArgumentException("Guide mode is not supported over MCP in v1.0. Use dry-run or background mode."),
                _ => throw new ArgumentException($"Unknown mode '{mode}'. Use 'dry-run' or 'background'.")
            };
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = ex.Message
                    }
                },
                IsError = true
            });
        }

        try
        {
            var handle = _manager.StartSession(taskText, sessionMode, target, cancellationToken);
            var result = new McpToolsCallResult
            {
                Content = new[]
                {
                    new McpContentItem
                    {
                        Type = "text",
                        Text = JsonSerializer.Serialize(new
                        {
                            sessionId = handle.SessionId,
                            taskText = handle.TaskText,
                            mode = handle.Mode.ToString(),
                            target
                        })
                    }
                }
            };
            return Task.FromResult(result);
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
                        Text = $"Failed to start session: {ex.Message}"
                    }
                },
                IsError = true
            });
        }
    }
}