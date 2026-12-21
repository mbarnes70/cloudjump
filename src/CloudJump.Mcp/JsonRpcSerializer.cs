using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudJump.Mcp;

/// <summary>
/// JSON-RPC 2.0 / MCP wire serializer: camelCase naming, null-omitting,
/// compact output, and a <see cref="JsonRpcId"/> converter that preserves
/// the id's wire form (number vs string vs null) verbatim.
///
/// Wire names are the CONTRACT (P5-1): protocolVersion, serverInfo,
/// clientInfo, inputSchema, nextCursor, isError — never C# property casing.
/// </summary>
public static class JsonRpcSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    static JsonRpcSerializer()
    {
        Options.Converters.Add(new JsonRpcIdConverter());
    }

    /// <summary>
    /// The shared serializer options. Callers that deserialize payloads
    /// (initialize params, tools/call params, schemas) MUST use these so
    /// wire names match in both directions.
    /// </summary>
    public static JsonSerializerOptions GetOptions() => Options;

    /// <summary>Serializes any response envelope (success or error) to one line.</summary>
    public static string Serialize<T>(T message) => JsonSerializer.Serialize(message, Options);

    /// <summary>Serializes a success response {jsonrpc, id, result}.</summary>
    public static string SerializeResponse<T>(JsonRpcResponse<T> response)
        => JsonSerializer.Serialize(response, Options);

    /// <summary>Serializes an error response {jsonrpc, id, error}.</summary>
    public static string SerializeErrorResponse(JsonRpcErrorResponse response)
        => JsonSerializer.Serialize(response, Options);

    /// <summary>Convenience: builds + serializes a success response.</summary>
    public static string SerializeResponse<T>(JsonRpcId id, T result)
        => SerializeResponse(new JsonRpcResponse<T> { Id = id, Result = result });

    /// <summary>
    /// Builds + serializes a tools/list success response
    /// {jsonrpc, id, result:{tools:[...], nextCursor?}}.
    /// </summary>
    public static string SerializeToolsListResponse(JsonRpcId id, McpToolsListResult result)
        => SerializeResponse(new JsonRpcResponse<McpToolsListResult> { Id = id, Result = result });

    /// <summary>
    /// Builds + serializes a tools/call success response
    /// {jsonrpc, id, result:{content:[...], isError?}}.
    /// </summary>
    public static string SerializeToolsCallResult(JsonRpcId id, McpToolsCallResult result)
        => SerializeResponse(new JsonRpcResponse<McpToolsCallResult> { Id = id, Result = result });

    /// <summary>
    /// Deserializes one inbound REQUEST line, enforcing the envelope
    /// contract: JSON object, jsonrpc == "2.0", non-empty method.
    /// Malformed JSON -> ParseError; contract violations -> InvalidRequest.
    /// </summary>
    public static JsonRpcRequest DeserializeRequest(string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.ParseError, "Invalid JSON: " + ex.Message, ex);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "request must be a JSON object");

            if (!root.TryGetProperty("jsonrpc", out var versionEl)
                || versionEl.ValueKind != JsonValueKind.String
                || versionEl.GetString() != "2.0")
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "request requires 'jsonrpc' equal to \"2.0\"");

            if (!root.TryGetProperty("method", out var methodEl)
                || methodEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(methodEl.GetString()))
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "request requires a non-empty 'method'");

            JsonRpcId id = JsonRpcId.Null;
            if (root.TryGetProperty("id", out var idEl))
                id = ReadId(idEl);

            JsonElement? ps = root.TryGetProperty("params", out var paramsEl)
                ? paramsEl.Clone()
                : null;

            return new JsonRpcRequest
            {
                Method = methodEl.GetString()!,
                Id = id,
                Params = ps,
            };
        }
    }

    /// <summary>
    /// Deserializes one outbound RESPONSE line and cross-checks it against
    /// the expected id. Returns a typed result-or-error wrapper.
    /// </summary>
    public static JsonRpcTypedResponse<T> DeserializeResponse<T>(string line, JsonRpcId expectedId)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.ParseError, "Invalid JSON: " + ex.Message, ex);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "response must be a JSON object");

            if (!root.TryGetProperty("jsonrpc", out var versionEl)
                || versionEl.ValueKind != JsonValueKind.String
                || versionEl.GetString() != "2.0")
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "response requires 'jsonrpc' equal to \"2.0\"");

            if (!root.TryGetProperty("id", out var idEl))
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "response is missing 'id'");

            JsonRpcId id = ReadId(idEl);
            if (!id.Equals(expectedId))
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    $"response id {id.ToDisplayString()} does not match expected {expectedId.ToDisplayString()}");

            bool hasResult = root.TryGetProperty("result", out var resultEl);
            bool hasError = root.TryGetProperty("error", out var errorEl);
            if (hasResult == hasError)
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "response must carry exactly one of 'result' or 'error'");

            if (hasError)
            {
                var error = JsonSerializer.Deserialize<JsonRpcError>(errorEl.GetRawText(), Options)
                    ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                        "error object could not be parsed");
                return new JsonRpcTypedResponse<T> { Id = id, Error = error };
            }

            var result = JsonSerializer.Deserialize<T>(resultEl.GetRawText(), Options)
                ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    "response carries a 'result' that could not be parsed");
            return new JsonRpcTypedResponse<T> { Id = id, Result = result };
        }
    }

    /// <summary>
    /// Reads an id element, rejecting forms JSON-RPC 2.0 forbids (objects,
    /// arrays, booleans). null is accepted and yields <see cref="JsonRpcId.Null"/>.
    /// </summary>
    private static JsonRpcId ReadId(JsonElement idEl)
    {
        return idEl.ValueKind switch
        {
            JsonValueKind.Number => new JsonRpcId(idEl.Clone()),
            JsonValueKind.String => new JsonRpcId(idEl.Clone()),
            JsonValueKind.Null => JsonRpcId.Null,
            _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                $"id must be a string, a number, or null (got {idEl.ValueKind})"),
        };
    }

    /// <summary>
    /// Converter that writes <see cref="JsonRpcId"/> in its preserved wire
    /// form and reads any id-shaped element back.
    /// </summary>
    private sealed class JsonRpcIdConverter : JsonConverter<JsonRpcId>
    {
        public override JsonRpcId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using JsonDocument doc = JsonDocument.ParseValue(ref reader);
            JsonElement el = doc.RootElement;
            return el.ValueKind switch
            {
                JsonValueKind.Number or JsonValueKind.String => new JsonRpcId(el.Clone()),
                JsonValueKind.Null => JsonRpcId.Null,
                _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest,
                    $"id must be a string, a number, or null (got {el.ValueKind})"),
            };
        }

        public override void Write(Utf8JsonWriter writer, JsonRpcId value, JsonSerializerOptions options)
            => value.WriteTo(writer);
    }
}