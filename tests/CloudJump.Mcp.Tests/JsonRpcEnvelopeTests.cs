using System.Text.Json;
using Xunit;

namespace CloudJump.Mcp.Tests;

/// <summary>
/// P5-1 wire-contract tests: exact wire names, round-trips, malformed-input
/// handling, and error-code mapping. No network, no %APPDATA% writes.
/// </summary>
public class JsonRpcEnvelopeTests
{
    // --- round-trips -------------------------------------------------------

    [Fact]
    public void Request_NumberId_RoundTrips()
    {
        const string line = """{"jsonrpc":"2.0","id":7,"method":"tools/list","params":{"cursor":"abc"}}""";
        JsonRpcRequest req = JsonRpcSerializer.DeserializeRequest(line);

        Assert.Equal("tools/list", req.Method);
        Assert.False(req.IsNotification);
        Assert.True(req.Id.IsNumber);
        Assert.Equal(7, req.Id.AsInt32());
        Assert.NotNull(req.Params);
        Assert.Equal(JsonValueKind.Object, req.Params!.Value.ValueKind);
    }

    [Fact]
    public void Request_StringId_RoundTrips()
    {
        const string line = """{"jsonrpc":"2.0","id":"req-42","method":"ping"}""";
        JsonRpcRequest req = JsonRpcSerializer.DeserializeRequest(line);

        Assert.Equal("ping", req.Method);
        Assert.True(req.Id.IsString);
        Assert.Equal("req-42", req.Id.AsString());
        Assert.Null(req.Params);
    }

    [Fact]
    public void Notification_HasNoId_AndIsFlagged()
    {
        const string line = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
        JsonRpcRequest req = JsonRpcSerializer.DeserializeRequest(line);

        Assert.True(req.IsNotification);
        Assert.True(req.Id.IsNull);
    }

    [Fact]
    public void SuccessResponse_Serializes_WithExactWireNames()
    {
        var response = new JsonRpcResponse<McpPingResult>
        {
            Id = new JsonRpcId(3),
            Result = new McpPingResult(),
        };

        string json = JsonRpcSerializer.SerializeResponse(response);

        Assert.Equal("""{"jsonrpc":"2.0","id":3,"result":{}}""", json);
    }

    [Fact]
    public void SuccessResponse_StringId_EchoesStringForm()
    {
        var response = new JsonRpcResponse<McpPingResult>
        {
            Id = new JsonRpcId("abc"),
            Result = new McpPingResult(),
        };

        string json = JsonRpcSerializer.SerializeResponse(response);

        Assert.Equal("""{"jsonrpc":"2.0","id":"abc","result":{}}""", json);
    }

    [Fact]
    public void ErrorResponse_Serializes_WithExactWireNames()
    {
        var response = new JsonRpcErrorResponse
        {
            Id = JsonRpcId.Null,
            Error = new JsonRpcError
            {
                Code = JsonRpcErrorCodes.ParseError,
                Message = "Invalid JSON: broken",
            },
        };

        string json = JsonRpcSerializer.SerializeErrorResponse(response);

        Assert.Equal(
            """{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Invalid JSON: broken"}}""",
            json);
    }

    [Fact]
    public void ErrorWithData_IncludesDataOnTheWire()
    {
        JsonElement data = JsonDocument.Parse("""{"hint":"try again"}""").RootElement.Clone();
        var response = new JsonRpcErrorResponse
        {
            Id = new JsonRpcId(1),
            Error = new JsonRpcError { Code = JsonRpcErrorCodes.InvalidParams, Message = "bad", Data = data },
        };

        string json = JsonRpcSerializer.SerializeErrorResponse(response);

        using JsonDocument parsed = JsonDocument.Parse(json); // must stay valid JSON
        JsonElement error = parsed.RootElement.GetProperty("error");
        Assert.Equal(JsonValueKind.Object, error.GetProperty("data").ValueKind);
        Assert.Equal("try again", error.GetProperty("data").GetProperty("hint").GetString());
    }

    [Fact]
    public void DeserializeResponse_TypedResult_MatchesExpectedId()
    {
        const string line = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18"}}""";
        JsonRpcTypedResponse<McpInitializeResult> typed =
            JsonRpcSerializer.DeserializeResponse<McpInitializeResult>(line, new JsonRpcId(1));

        Assert.False(typed.IsError);
        Assert.Equal("2025-06-18", typed.Result!.ProtocolVersion);
    }

    [Fact]
    public void DeserializeResponse_ErrorResult_CarriesCodeAndMessage()
    {
        const string line = """{"jsonrpc":"2.0","id":2,"error":{"code":-32601,"message":"Method 'x' not found"}}""";
        JsonRpcTypedResponse<McpPingResult> typed =
            JsonRpcSerializer.DeserializeResponse<McpPingResult>(line, new JsonRpcId(2));

        Assert.True(typed.IsError);
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, typed.Error!.Code);
        Assert.Contains("not found", typed.Error.Message);
    }

    [Fact]
    public void DeserializeResponse_IdMismatch_ThrowsInvalidRequest()
    {
        const string line = """{"jsonrpc":"2.0","id":99,"result":{}}""";
        JsonRpcException ex = Assert.Throws<JsonRpcException>(
            () => JsonRpcSerializer.DeserializeResponse<McpPingResult>(line, new JsonRpcId(1)));
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, ex.ErrorCode);
    }

    // --- malformed input ---------------------------------------------------

    [Theory]
    [InlineData("""{"id":1,"method":"ping"}""", JsonRpcErrorCodes.InvalidRequest)]          // missing jsonrpc
    [InlineData("""{"jsonrpc":"1.0","id":1,"method":"ping"}""", JsonRpcErrorCodes.InvalidRequest)] // wrong version
    [InlineData("""{"jsonrpc":"2.0","id":1}""", JsonRpcErrorCodes.InvalidRequest)]           // missing method
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":""}""", JsonRpcErrorCodes.InvalidRequest)]     // empty method
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"   "}""", JsonRpcErrorCodes.InvalidRequest)]  // whitespace method
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"ping""", JsonRpcErrorCodes.ParseError)]        // broken JSON
    [InlineData("""not json at all""", JsonRpcErrorCodes.ParseError)]
    [InlineData("""[1,2,3]""", JsonRpcErrorCodes.InvalidRequest)]                            // array root
    public void DeserializeRequest_Malformed_ThrowsWithMappedCode(string line, int expectedCode)
    {
        JsonRpcException ex = Assert.Throws<JsonRpcException>(
            () => JsonRpcSerializer.DeserializeRequest(line));
        Assert.Equal(expectedCode, ex.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":{},"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":[],"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":true,"method":"ping"}""")]
    public void DeserializeRequest_BadIdForms_ThrowInvalidRequest(string line)
    {
        JsonRpcException ex = Assert.Throws<JsonRpcException>(
            () => JsonRpcSerializer.DeserializeRequest(line));
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, ex.ErrorCode);
    }

    // --- error codes --------------------------------------------------------

    [Fact]
    public void StandardErrorCodes_HaveSpecValues()
    {
        Assert.Equal(-32700, JsonRpcErrorCodes.ParseError);
        Assert.Equal(-32600, JsonRpcErrorCodes.InvalidRequest);
        Assert.Equal(-32601, JsonRpcErrorCodes.MethodNotFound);
        Assert.Equal(-32602, JsonRpcErrorCodes.InvalidParams);
        Assert.Equal(-32603, JsonRpcErrorCodes.InternalError);
    }

    [Fact]
    public void JsonRpcException_CarriesItsErrorCode()
    {
        var ex = new JsonRpcException(JsonRpcErrorCodes.InternalError, "boom");
        Assert.Equal(JsonRpcErrorCodes.InternalError, ex.ErrorCode);
        Assert.Equal("boom", ex.Message);
    }
}