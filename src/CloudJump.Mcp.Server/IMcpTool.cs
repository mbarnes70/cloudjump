using System.Text.Json;
using CloudJump.Mcp;

namespace CloudJump.Mcp.Server;

/// <summary>
/// A tool exposed through the MCP tools/call dispatch. Implementations are
/// registered in <see cref="McpToolRegistry"/> and served on the wire as
/// <see cref="CloudJump.Mcp.McpTool"/> entries by the registry.
///
/// P5-2 decision (documented choice):
/// - The schema is carried as a <see cref="JsonElement"/> holding a JSON-Schema
///   object. P5-1's strongly-typed <c>McpInputSchema</c> class is too narrow for
///   real tool schemas (no oneOf/anyOf, fixed properties), so the seam keeps
///   the raw schema object and embeds it into the wire <c>McpTool.InputSchema</c>
///   via <c>JsonSerializer.Deserialize&lt;McpInputSchema&gt;</c> at tools/list time.
/// - Results use P5-1's <see cref="McpToolsCallResult"/> so the server host can
///   hand them straight to <see cref="JsonRpcSerializer.SerializeToolsCallResult"/>
///   without a conversion layer.
/// - A throwing tool must NOT kill the server: the host catches the exception
///   and converts it into a tools/call result with <c>isError=true</c>
///   (MCP convention for tool-level failures).
/// </summary>
public interface IMcpTool
{
    /// <summary>Tool name; must match the wire "name" used in tools/call.</summary>
    string Name { get; }

    /// <summary>Human/LLM-readable description (wire "description").</summary>
    string Description { get; }

    /// <summary>
    /// JSON-Schema object describing the tool's "arguments" parameter.
    /// Serialized into the tools/list entry's inputSchema.
    /// </summary>
    JsonElement InputSchema { get; }

    /// <summary>
    /// Invokes the tool. <paramref name="arguments"/> is the parsed tools/call
    /// "arguments" object; it may be a <see cref="JsonElement.ValueKind.None"/>
    /// value when the client sent no arguments.
    /// </summary>
    Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken);
}
