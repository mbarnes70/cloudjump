using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudJump.Mcp;

/// <summary>
/// The MCP protocol revision advertised by servers and negotiated at
/// 'initialize' time. A real MCP spec revision (ISO-date form); bump this
/// single constant when targeting a newer revision.
/// </summary>
public static class McpProtocolVersion
{
    public const string Value = "2025-06-18";
}

/// <summary>Client identity sent in initialize params (wire "clientInfo").</summary>
public sealed class McpClientInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";
}

/// <summary>Server identity returned by initialize (wire "serverInfo").</summary>
public sealed class McpServerInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";
}

/// <summary>
/// The tools capability facet of a server's initialize result. The empty
/// object signals "this server exposes tools" (wire: {"tools":{}}).
/// </summary>
public sealed class McpToolsCapability
{
}

/// <summary>Capabilities advertised in an initialize result.</summary>
public sealed class McpServerCapabilities
{
    /// <summary>The tools capability; serializes to {} (present = supported).</summary>
    [JsonPropertyName("tools")]
    public McpToolsCapability Tools { get; set; } = new();
}

/// <summary>initialize request params (wire-accurate, camelCase).</summary>
public sealed class McpInitializeRequest
{
    /// <summary>
    /// The protocol version the CLIENT proposes. Any string is accepted at
    /// the model layer — negotiation is the server host's job (P5-2 decision).
    /// </summary>
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = "";

    /// <summary>Client capabilities; kept raw (servers only need to know shape).</summary>
    [JsonPropertyName("capabilities")]
    public JsonElement? Capabilities { get; set; }

    /// <summary>Who the client is.</summary>
    [JsonPropertyName("clientInfo")]
    public McpClientInfo? ClientInfo { get; set; }
}

/// <summary>initialize result (wire-accurate; "instructions" omitted when null).</summary>
public sealed class McpInitializeResult
{
    /// <summary>The protocol version the server settled on.</summary>
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = McpProtocolVersion.Value;

    /// <summary>Server capabilities ({"tools":{}} for a tools server).</summary>
    [JsonPropertyName("capabilities")]
    public McpServerCapabilities Capabilities { get; set; } = new();

    /// <summary>Server identity.</summary>
    [JsonPropertyName("serverInfo")]
    public McpServerInfo ServerInfo { get; set; } = new();

    /// <summary>Optional human/LLM-readable usage instructions; null = omitted.</summary>
    [JsonPropertyName("instructions")]
    public string? Instructions { get; set; }
}

/// <summary>ping result: the empty object {}.</summary>
public sealed class McpPingResult
{
}

/// <summary>
/// A JSON-Schema object describing a tool's arguments. Models the facets the
/// P5-1 wire contract names ($schema, type, properties, required); unknown
/// facets ride along in <see cref="ExtensionData"/> so nothing is lost on
/// round-trip. NOTE: "type" is modeled as a single string — the common case
/// for tool argument schemas ("object"); array-form type unions are a known
/// P5-1 wire-model limit (see McpToolRegistry's raw-schema seam).
/// </summary>
public sealed class McpInputSchema
{
    /// <summary>The JSON-Schema dialect URI (wire "$schema").</summary>
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    /// <summary>The schema type facet (typically "object").</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>Per-property schemas (wire "properties"); null = absent.</summary>
    [JsonPropertyName("properties")]
    public Dictionary<string, JsonElement>? Properties { get; set; }

    /// <summary>Required property names (wire "required"); null = absent.</summary>
    [JsonPropertyName("required")]
    public string[]? Required { get; set; }

    /// <summary>Any other JSON members of the schema object (lossless passthrough).</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>One entry of a tools/list result (wire-accurate).</summary>
public sealed class McpTool
{
    /// <summary>The tool's wire name (used by tools/call).</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Human/LLM-readable description; null = omitted.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>The JSON-Schema for the tool's arguments.</summary>
    [JsonPropertyName("inputSchema")]
    public McpInputSchema InputSchema { get; set; } = new();

    /// <summary>Optional tool annotations; null = omitted. Extension point kept raw.</summary>
    [JsonPropertyName("annotations")]
    public JsonElement? Annotations { get; set; }

    /// <summary>
    /// Parses one tools/list entry from its wire element, enforcing the
    /// required facets: object shape, non-empty name, inputSchema present
    /// AND a JSON object. Throws <see cref="JsonRpcException"/> with
    /// InvalidParams on any violation.
    /// </summary>
    public static McpTool Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "tool entry must be a JSON object");

        string name = element.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()!
            : "";
        if (string.IsNullOrWhiteSpace(name))
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "tool entry requires a non-empty 'name'");

        if (!element.TryGetProperty("inputSchema", out var schemaEl)
            || schemaEl.ValueKind != JsonValueKind.Object)
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                $"tool '{name}' requires an 'inputSchema' that is a JSON object");

        var tool = new McpTool
        {
            Name = name,
            Description = element.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString()
                : null,
            InputSchema = JsonSerializer.Deserialize<McpInputSchema>(schemaEl.GetRawText(), JsonRpcSerializer.GetOptions())
                ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                    $"tool '{name}' has an unreadable 'inputSchema'"),
            Annotations = element.TryGetProperty("annotations", out var annEl) ? annEl.Clone() : null,
        };
        return tool;
    }
}

/// <summary>tools/list request params: the optional pagination cursor.</summary>
public sealed class McpToolsListRequest
{
    /// <summary>Opaque cursor from a previous page; null/absent = first page.</summary>
    [JsonPropertyName("cursor")]
    public string? Cursor { get; set; }
}

/// <summary>tools/list result (wire-accurate; "nextCursor" omitted when null).</summary>
public sealed class McpToolsListResult
{
    /// <summary>The tool entries, in registry order.</summary>
    [JsonPropertyName("tools")]
    public McpTool[] Tools { get; set; } = [];

    /// <summary>Cursor for the next page; null = no more pages.</summary>
    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }
}

/// <summary>One piece of a tools/call result's content array.</summary>
public sealed class McpContentItem
{
    /// <summary>
    /// The content type. "text" is implemented; "image" and "resource" are
    /// clean extension points (the type is a free string, extra members ride
    /// in <see cref="ExtensionData"/>) but are NOT validated beyond presence.
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    /// <summary>The text payload; required when Type is "text".</summary>
    [JsonPropertyName("text")]
    public string? Text { get; set; }

    /// <summary>Any other members (e.g. future image data); lossless passthrough.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// Validates the item: a type is required, and text items must carry
    /// text. Throws <see cref="JsonRpcException"/> (InvalidParams) otherwise.
    /// </summary>
    public McpContentItem Validate()
    {
        if (string.IsNullOrWhiteSpace(Type))
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "content item requires a 'type'");
        if (string.Equals(Type, "text", StringComparison.Ordinal) && Text is null)
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "text content item requires a 'text' field");
        return this;
    }

    /// <summary>
    /// Parses one content item from its wire element with the same validation
    /// as <see cref="Validate"/>, plus the object-shape check.
    /// </summary>
    public static McpContentItem Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "content item must be a JSON object");

        var item = new McpContentItem
        {
            Type = element.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString()!
                : "",
            Text = element.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
                ? textEl.GetString()
                : null,
        };
        foreach (var pair in element.EnumerateObject())
        {
            if (pair.Name is "type" or "text") continue;
            item.ExtensionData ??= new Dictionary<string, JsonElement>();
            item.ExtensionData[pair.Name] = pair.Value.Clone();
        }
        return item.Validate();
    }
}

/// <summary>tools/call request params (wire-accurate).</summary>
public sealed class McpToolsCallRequest
{
    /// <summary>The tool to invoke; REQUIRED (validated by <see cref="Validate"/>).</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The argument object; null/absent when the client sent none.</summary>
    [JsonPropertyName("arguments")]
    public JsonElement? Arguments { get; set; }

    /// <summary>
    /// Enforces the tools/call contract: 'name' is required. Throws
    /// <see cref="JsonRpcException"/> (InvalidParams) otherwise.
    /// </summary>
    public McpToolsCallRequest Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams,
                "tools/call requires a non-empty 'name'");
        return this;
    }
}

/// <summary>
/// A tools/call result. Tool-level failures are reported as a RESULT with
/// <see cref="IsError"/> = true (MCP convention), never as a protocol error.
/// </summary>
public sealed class McpToolsCallResult
{
    /// <summary>The content items (text for now).</summary>
    [JsonPropertyName("content")]
    public McpContentItem[] Content { get; set; } = [];

    /// <summary>True when the tool failed; null/false = success (omitted on the wire when null).</summary>
    [JsonPropertyName("isError")]
    public bool? IsError { get; set; }
}