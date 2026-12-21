using System.Text.Json;
using CloudJump.Mcp;

namespace CloudJump.Mcp.Server.Tools;

/// <summary>
/// Fake tool for tests/demos (P5-2): always returns a tools/call result with
/// isError=true and a fixed message. Used to prove the error path.
/// </summary>
public sealed class FailTool : IMcpTool
{
    public string Name => "fail";

    public string Description => "Always fails with isError=true (test/demo tool).";

    public JsonElement InputSchema { get; } =
        JsonDocument.Parse("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object"}""").RootElement.Clone();

    public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var result = new McpToolsCallResult
        {
            Content = new[]
            {
                new McpContentItem
                {
                    Type = "text",
                    Text = "fail tool: intentional failure (test)"
                }
            },
            IsError = true
        };
        return Task.FromResult(result);
    }
}

/// <summary>
/// Fake tool for tests (P5-2): THROWS instead of returning. Proves the host
/// converts a throwing tool into a tools/call result with isError=true without
/// killing the server loop.
/// </summary>
public sealed class ThrowingTool : IMcpTool
{
    public string Name => "thrower";

    public string Description => "Always throws (test/demo tool proving host resilience).";

    public JsonElement InputSchema { get; } =
        JsonDocument.Parse("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object"}""").RootElement.Clone();

    public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
        => throw new InvalidOperationException("thrower tool: intentional exception (test)");
}
