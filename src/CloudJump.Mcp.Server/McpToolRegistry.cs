using System.Text.Json;
using CloudJump.Mcp;

namespace CloudJump.Mcp.Server;

/// <summary>
/// Registry of <see cref="IMcpTool"/> instances. Serves tools/list and
/// dispatches tools/call. Registration order is preserved in listings.
/// </summary>
public sealed class McpToolRegistry
{
    private readonly List<IMcpTool> _tools = new();
    private readonly Dictionary<string, IMcpTool> _byName = new(StringComparer.Ordinal);

    /// <summary>Number of registered tools.</summary>
    public int Count => _tools.Count;

    /// <summary>
    /// Registers a tool. Duplicate names are rejected (a second tool with the
    /// same wire name would make tools/call dispatch ambiguous).
    /// </summary>
    public void Register(IMcpTool tool)
    {
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (string.IsNullOrWhiteSpace(tool.Name))
            throw new ArgumentException("Tool name must not be null or whitespace", nameof(tool));
        if (_byName.ContainsKey(tool.Name))
            throw new ArgumentException($"Tool '{tool.Name}' is already registered", nameof(tool));
        _tools.Add(tool);
        _byName[tool.Name] = tool;
    }

    /// <summary>Looks up a tool by exact (ordinal) name.</summary>
    public bool TryGet(string name, out IMcpTool tool)
    {
        tool = null!;
        if (string.IsNullOrEmpty(name)) return false;
        return _byName.TryGetValue(name, out tool!);
    }

    /// <summary>
    /// Builds the tools/list wire result: each registered tool mapped to a
    /// <see cref="McpTool"/> with its description and JSON-Schema inputSchema.
    /// The tool's <see cref="IMcpTool.InputSchema"/> element is converted into
    /// P5-1's <see cref="McpInputSchema"/> type (which models the $schema,
    /// type, properties and required facets; this is a P5-1 wire-model limit).
    /// </summary>
    public McpToolsListResult BuildListResult()
    {
        var wireTools = _tools.Select(t =>
            new McpTool
            {
                Name = t.Name,
                Description = t.Description,
                // Convert the raw JSON-Schema element into the P5-1 wire type.
                InputSchema = JsonSerializer.Deserialize<McpInputSchema>(
                    t.InputSchema.GetRawText(),
                    JsonRpcSerializer.GetOptions()) ?? new McpInputSchema()
            }).ToArray();

        return new McpToolsListResult { Tools = wireTools };
    }
}
