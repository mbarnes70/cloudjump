using System.Text.Json;
using CloudJump.Mcp;

namespace CloudJump.Mcp.Server.Tools;

/// <summary>
/// Fake tool for tests/demos (P5-2): returns the tools/call "arguments"
/// object back as a text content item. Always succeeds.
/// </summary>
public sealed class EchoTool : IMcpTool
{
    public string Name => "echo";

    public string Description => "Echoes the provided arguments back as text (test/demo tool).";

    public JsonElement InputSchema { get; } =
        JsonDocument.Parse("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object"}""").RootElement.Clone();

    public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        // arguments may be ValueKind.None when the client sent none.
        string text = arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? "(no arguments)"
            : arguments.GetRawText();

        var result = new McpToolsCallResult
        {
            Content = new[]
            {
                new McpContentItem
                {
                    Type = "text",
                    Text = text
                }
            }
        };
        return Task.FromResult(result);
    }
}
