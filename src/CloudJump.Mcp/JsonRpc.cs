using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudJump.Mcp;

/// <summary>
/// A JSON-RPC 2.0 request id: a number, a string, or null (notifications).
/// The wire form is whatever the client sent — the server MUST echo the SAME
/// id type back, so the raw JSON element is preserved verbatim.
/// </summary>
public readonly struct JsonRpcId : IEquatable<JsonRpcId>
{
    private readonly JsonElement _element;

    /// <summary>The null id (used for parse errors whose id is unknown).</summary>
    public static JsonRpcId Null => default;

    public JsonRpcId(int value) => _element = JsonSerializer.SerializeToElement(value);
    public JsonRpcId(long value) => _element = JsonSerializer.SerializeToElement(value);
    public JsonRpcId(string value) => _element = JsonSerializer.SerializeToElement(value);

    internal JsonRpcId(JsonElement element) => _element = element;

    /// <summary>True when this id is null/absent (a notification has no id).</summary>
    public bool IsNull => _element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

    /// <summary>True when the id is a JSON number.</summary>
    public bool IsNumber => _element.ValueKind == JsonValueKind.Number;

    /// <summary>True when the id is a JSON string.</summary>
    public bool IsString => _element.ValueKind == JsonValueKind.String;

    /// <summary>The numeric value; throws when the id is not a number.</summary>
    public int AsInt32()
    {
        if (!IsNumber) throw new InvalidOperationException($"id is not a number (kind={_element.ValueKind})");
        return _element.GetInt32();
    }

    /// <summary>The string value; throws when the id is not a string.</summary>
    public string AsString()
    {
        if (!IsString) throw new InvalidOperationException($"id is not a string (kind={_element.ValueKind})");
        return _element.GetString()!;
    }

    /// <summary>Human-readable form for error messages ("null", "1", "\"abc\"").</summary>
    public string ToDisplayString()
        => IsNull ? "null" : _element.GetRawText();

    /// <summary>Writes the id (number, string, or null) to the writer.</summary>
    internal void WriteTo(Utf8JsonWriter writer)
    {
        switch (_element.ValueKind)
        {
            case JsonValueKind.Number:
                writer.WriteRawValue(_element.GetRawText());
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(_element.GetString());
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    public bool Equals(JsonRpcId other)
    {
        if (IsNull && other.IsNull) return true;
        if (IsNull || other.IsNull) return false;
        if (_element.ValueKind != other._element.ValueKind) return false;
        return _element.ValueKind == JsonValueKind.String
            ? string.Equals(_element.GetString(), other._element.GetString(), StringComparison.Ordinal)
            : string.Equals(_element.GetRawText(), other._element.GetRawText(), StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => obj is JsonRpcId other && Equals(other);
    public override int GetHashCode() => IsNull ? 0 : _element.ValueKind.GetHashCode() ^ StringComparer.Ordinal.GetHashCode(_element.GetRawText());
    public override string ToString() => ToDisplayString();
}

/// <summary>Standard JSON-RPC 2.0 error codes (spec §4.4 / §5).</summary>
public static class JsonRpcErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
}

/// <summary>
/// A JSON-RPC / MCP validation or protocol failure carrying the error code
/// that belongs on the wire. Thrown by the serializer's validators and by
/// the Parse/Validate seams of the MCP model types.
/// </summary>
public sealed class JsonRpcException : Exception
{
    public JsonRpcException(int errorCode, string message) : base(message)
        => ErrorCode = errorCode;

    public JsonRpcException(int errorCode, string message, Exception inner) : base(message, inner)
        => ErrorCode = errorCode;

    /// <summary>The JSON-RPC error code to report on the wire.</summary>
    public int ErrorCode { get; }
}

/// <summary>
/// An inbound JSON-RPC 2.0 request. A request WITHOUT an id (or with a null
/// id) is a notification: it must never receive a response.
/// </summary>
public sealed class JsonRpcRequest
{
    /// <summary>The method name (non-empty; validated at deserialize time).</summary>
    public string Method { get; init; } = "";

    /// <summary>The request id; <see cref="JsonRpcId.Null"/> for notifications.</summary>
    public JsonRpcId Id { get; init; }

    /// <summary>The optional params object (raw element; kept untouched).</summary>
    public JsonElement? Params { get; init; }

    /// <summary>True when this is a notification (no id → no response allowed).</summary>
    public bool IsNotification => Id.IsNull;
}

/// <summary>An outbound JSON-RPC 2.0 success response: {jsonrpc, id, result}.</summary>
/// <typeparam name="T">The result payload type.</typeparam>
public sealed class JsonRpcResponse<T>
{
    /// <summary>Always "2.0". Wire name is lowercase "jsonrpc" (spec).</summary>
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    /// <summary>Echoes the request id (same type as the request sent).</summary>
    public JsonRpcId Id { get; init; }

    /// <summary>The result payload.</summary>
    public T? Result { get; init; }
}

/// <summary>The {code, message, data?} object of a JSON-RPC error response.</summary>
public sealed class JsonRpcError
{
    /// <summary>The error code (one of <see cref="JsonRpcErrorCodes"/> or server-defined).</summary>
    public int Code { get; init; }

    /// <summary>Human-readable explanation of the error.</summary>
    public string Message { get; init; } = "";

    /// <summary>Optional extra data; omitted from the wire when null.</summary>
    public JsonElement? Data { get; init; }
}

/// <summary>An outbound JSON-RPC 2.0 error response: {jsonrpc, id, error}.</summary>
public sealed class JsonRpcErrorResponse
{
    /// <summary>Always "2.0". Wire name is lowercase "jsonrpc" (spec).</summary>
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    /// <summary>The request id when known; null for parse errors.</summary>
    public JsonRpcId Id { get; init; }

    /// <summary>The error object.</summary>
    public JsonRpcError Error { get; init; } = new();
}

/// <summary>
/// The typed outcome of deserializing a response line: either a result of
/// type <typeparamref name="T"/> or an error. Exactly one is populated.
/// NOTE: <see cref="Result"/> is deliberately non-nullable (the delivered
/// P5-2 tests dereference it without null-forgiving); it is only null-ish
/// (default) on error responses, which callers must not read.
/// </summary>
public sealed class JsonRpcTypedResponse<T>
{
    /// <summary>The id echoed by the server.</summary>
    public JsonRpcId Id { get; init; }

    /// <summary>The typed result. Only valid when <see cref="IsError"/> is false.</summary>
    public T Result { get; init; } = default!;

    /// <summary>The error object; null when the response was a result.</summary>
    public JsonRpcError? Error { get; init; }

    /// <summary>True when the server answered with an error object.</summary>
    public bool IsError => Error is not null;
}