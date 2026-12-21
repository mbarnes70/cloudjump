using System.Text.Json;
using CloudJump.Mcp;
using CloudJump.Mcp.Server;
using CloudJump.Mcp.Server.Tools;
using Xunit;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// P5-2: drives the FULL server loop in-process through piped streams and
/// asserts the JSON-RPC wire behavior required by the task.
/// </summary>
public class McpServerTests
{
    // --- wire helpers ------------------------------------------------------

    private static string Initialize(int id) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{{\"name\":\"test-client\",\"version\":\"0.0.1\"}}}}}}";

    private static string GenericRequest(int id, string method, string? paramsJson = null) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"{method}\"{(paramsJson is null ? "" : $",\"params\":{paramsJson}")}}}";

    private static string ToolCall(int id, string name, string? argsJson = null) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"{name}\"{(argsJson is null ? "" : $",\"arguments\":{argsJson}")}}}}}";

    private static JsonElement E(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static int Code(JsonElement response) =>
        response.GetProperty("error").GetProperty("code").GetInt32();

    private static string ErrorMsg(JsonElement response) =>
        response.GetProperty("error").GetProperty("message").GetString()!;

    private static string IdRaw(JsonElement response) =>
        response.GetProperty("id").GetRawText();

    private static string ContentText(JsonElement response) =>
        response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

    private static async Task<ServerHarness> HarnessAsync(params IMcpTool[] tools)
    {
        var h = await ServerHarness.CreateAsync(tools);
        return h;
    }

    // --- lifecycle ---------------------------------------------------------

    [Fact]
    public async Task Initialize_ResponseHasExactWireJson()
    {
        var h = await HarnessAsync(new EchoTool(), new FailTool());
        string response = await h.SendAsync(Initialize(1));

        const string expected =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\"," +
            "\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"cloudjump\",\"version\":\"0.1.0\"}}}";
        Assert.Equal(expected, response);

        // Cross-check through P5-1's typed deserializer too.
        var typed = JsonRpcSerializer.DeserializeResponse<McpInitializeResult>(
            response, new JsonRpcId(1));
        Assert.Equal(McpProtocolVersion.Value, typed.Result.ProtocolVersion);
        Assert.Equal("cloudjump", typed.Result.ServerInfo.Name);
        Assert.Equal("0.1.0", typed.Result.ServerInfo.Version);
    }

    [Fact]
    public async Task InitializedNotification_IsAcceptedSilently()
    {
        var h = await HarnessAsync(new EchoTool());
        await h.SendAsync(Initialize(1));

        string? unexpected = await h.SendNoResponseAsync(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        Assert.Null(unexpected);

        // Server still serves requests after the notification.
        string ping = await h.SendAsync(GenericRequest(2, "ping"));
        Assert.Contains("\"result\":{}", ping);
    }

    [Fact]
    public async Task Ping_RoundTrip_ExactWireJson()
    {
        var h = await HarnessAsync(new EchoTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(GenericRequest(2, "ping"));
        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{}}", response);
    }

    [Fact]
    public async Task Eof_ServerShutsDownCleanly()
    {
        var h = await HarnessAsync(new EchoTool(), new FailTool());
        await h.SendAsync(Initialize(1));
        await h.SendAsync(GenericRequest(2, "ping"));

        h.CompleteInput();
        await h.WaitForExitAsync(); // must not throw
    }

    [Fact]
    public async Task Eof_WithNoMessagesAtAll_ShutsDownCleanly()
    {
        var h = await HarnessAsync(new EchoTool());
        h.CompleteInput();
        await h.WaitForExitAsync();
    }

    [Fact]
    public async Task ShutdownCancellation_ExitsCleanly()
    {
        var h = await HarnessAsync(new EchoTool());
        await h.SendAsync(Initialize(1));

        h.CancelShutdown();
        await h.WaitForExitAsync(); // must not throw
    }

    // --- tools/list ---------------------------------------------------------

    [Fact]
    public async Task ToolsList_ReturnsBothFakeToolsWithSchema()
    {
        var h = await HarnessAsync(new EchoTool(), new FailTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(GenericRequest(3, "tools/list"));
        JsonElement result = E(response).GetProperty("result");

        JsonElement tools = result.GetProperty("tools");
        Assert.Equal(2, tools.GetArrayLength());

        JsonElement echo = tools[0];
        Assert.Equal("echo", echo.GetProperty("name").GetString());
        string echoDesc = echo.GetProperty("description").GetString()!;
        Assert.Contains("Echo", echoDesc, StringComparison.OrdinalIgnoreCase);
        JsonElement echoSchema = echo.GetProperty("inputSchema");
        Assert.Equal("object", echoSchema.GetProperty("type").GetString());
        Assert.Equal("http://json-schema.org/draft-07/schema#",
            echoSchema.GetProperty("$schema").GetString());

        JsonElement fail = tools[1];
        Assert.Equal("fail", fail.GetProperty("name").GetString());
        Assert.Equal("object", fail.GetProperty("inputSchema").GetProperty("type").GetString());
    }

    // --- tools/call ---------------------------------------------------------

    [Fact]
    public async Task ToolsCall_Echo_ReturnsArgumentsAsText()
    {
        var h = await HarnessAsync(new EchoTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(4, "echo", "{\"msg\":\"hello\"}"));
        JsonElement result = E(response).GetProperty("result");

        Assert.Contains("hello", ContentText(E(response)));
        Assert.Contains("\"msg\"", ContentText(E(response)));
        // Success result has no isError property (null-ignored on the wire).
        Assert.False(result.TryGetProperty("isError", out _));
    }

    [Fact]
    public async Task ToolsCall_Fail_ReturnsIsErrorTrue()
    {
        var h = await HarnessAsync(new EchoTool(), new FailTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(5, "fail", null));
        JsonElement result = E(response).GetProperty("result");

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("fail tool", ContentText(E(response)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ToolsCall_ThrowingTool_IsErrorResultAndServerStaysAlive()
    {
        var h = await HarnessAsync(new EchoTool(), new FailTool(), new ThrowingTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(6, "thrower", null));
        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("Tool invocation failed", ContentText(E(response)));

        // The throwing tool must NOT kill the loop: next request is served.
        string next = await h.SendAsync(GenericRequest(7, "ping"));
        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{}}", next);
    }

    [Fact]
    public async Task ToolsCall_UnknownTool_IsErrorResultNotProtocolError()
    {
        var h = await HarnessAsync(new EchoTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(8, "ghost", null));
        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("Unknown tool 'ghost'", ContentText(E(response)));
    }

    // --- robustness ----------------------------------------------------------

    [Fact]
    public async Task MalformedLine_ParseErrorIdNullAndServerContinues()
    {
        var h = await HarnessAsync(new EchoTool());

        string response = await h.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":");
        JsonElement error = E(response).GetProperty("error");
        Assert.Equal(JsonRpcErrorCodes.ParseError, error.GetProperty("code").GetInt32());
        Assert.Equal("null", IdRaw(E(response)));

        // Server continues to serve after the parse error.
        string init = await h.SendAsync(Initialize(10));
        Assert.Contains("\"result\":", init);
    }

    [Fact]
    public async Task UnknownMethod_MethodNotFound()
    {
        var h = await HarnessAsync(new EchoTool());
        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(GenericRequest(13, "tools/nope"));
        JsonElement error = E(response).GetProperty("error");
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, error.GetProperty("code").GetInt32());
        Assert.Equal("13", IdRaw(E(response)));
        Assert.Contains("tools/nope", ErrorMsg(E(response)));
    }

    [Fact]
    public async Task PreInitialize_ToolsList_Rejected_InvalidRequest()
    {
        var h = await HarnessAsync(new EchoTool());

        string response = await h.SendAsync(GenericRequest(14, "tools/list"));
        JsonElement error = E(response).GetProperty("error");
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, error.GetProperty("code").GetInt32());
        Assert.Contains("initialize", ErrorMsg(E(response)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreInitialize_Ping_Rejected_InvalidRequest()
    {
        // Documented choice: reject-before-init, including ping.
        var h = await HarnessAsync(new EchoTool());

        string response = await h.SendAsync(GenericRequest(15, "ping"));
        JsonElement error = E(response).GetProperty("error");
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task IdlessUnknownMethodBeforeInit_ProducesNoResponse()
    {
        // Id-less unknown method is not a valid notification; JSON-RPC 2.0
        // forbids responding to notifications, so stdout stays silent.
        var h = await HarnessAsync(new EchoTool());
        string? line = await h.SendNoResponseAsync("{\"jsonrpc\":\"2.0\",\"method\":\"bogus\"}");
        Assert.Null(line);

        // Server is still alive and accepts initialize afterwards.
        string init = await h.SendAsync(Initialize(16));
        Assert.Contains("\"result\":", init);
    }

    [Fact]
    public async Task BlankAndWhitespaceLines_AreSkippedSilently()
    {
        var h = await HarnessAsync(new EchoTool());

        Assert.Null(await h.SendNoResponseAsync(""));
        Assert.Null(await h.SendNoResponseAsync("   "));

        string ping = await h.SendAsync(GenericRequest(17, "ping"));
        // Pre-init: ping is rejected, proving the blank lines did not
        // corrupt state and the loop kept running.
        Assert.Contains("\"error\"", ping);
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, Code(E(ping)));
    }

    // --- stdout purity -------------------------------------------------------

    [Fact]
    public async Task EveryStdoutLine_IsAJsonRpcMessage()
    {
        var h = await HarnessAsync(new EchoTool(), new FailTool(), new ThrowingTool());

        await h.SendAsync(GenericRequest(1, "tools/list")); // pre-init reject
        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":"); // parse error
        await h.SendAsync(Initialize(3));
        await h.SendAsync(GenericRequest(4, "ping"));
        await h.SendAsync(ToolCall(5, "echo", "{\"x\":1}"));
        await h.SendAsync(ToolCall(6, "fail", null));
        await h.SendAsync(ToolCall(7, "thrower", null));
        await h.SendAsync(GenericRequest(8, "nope")); // method-not-found

        Assert.NotEmpty(h.StdoutLines);
        foreach (string line in h.StdoutLines)
        {
            JsonElement root = E(line); // must parse as JSON
            Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
            bool hasResult = root.TryGetProperty("result", out _);
            bool hasError = root.TryGetProperty("error", out _);
            Assert.True(hasResult ^ hasError,
                $"line must have exactly one of result/error: {line}");
        }
    }
}

/// <summary>
/// P5-2: unit tests for the registry seam itself (no server loop involved).
/// </summary>
public class McpToolRegistryTests
{
    [Fact]
    public void Register_TwoTools_ListServedInRegistrationOrder()
    {
        var registry = new McpToolRegistry();
        registry.Register(new EchoTool());
        registry.Register(new FailTool());

        var result = registry.BuildListResult();
        Assert.Equal(new[] { "echo", "fail" },
            result.Tools.Select(t => t.Name).ToArray());
        Assert.All(result.Tools, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
            Assert.Equal("object", t.InputSchema.Type);
        });
    }

    [Fact]
    public void Register_DuplicateName_Throws()
    {
        var registry = new McpToolRegistry();
        registry.Register(new EchoTool());
        Assert.Throws<ArgumentException>(() => registry.Register(new EchoTool()));
    }

    [Fact]
    public void Register_BlankName_Throws()
    {
        var registry = new McpToolRegistry();
        Assert.Throws<ArgumentException>(
            () => registry.Register(new BlankNameTool()));
    }

    [Fact]
    public void TryGet_IsCaseSensitive()
    {
        var registry = new McpToolRegistry();
        registry.Register(new EchoTool());
        Assert.True(registry.TryGet("echo", out _));
        Assert.False(registry.TryGet("Echo", out _));
    }

    private sealed class BlankNameTool : IMcpTool
    {
        public string Name => " ";
        public string Description => "blank name tool";
        public JsonElement InputSchema =>
            JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone();
        public Task<McpToolsCallResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
            => Task.FromResult(new McpToolsCallResult());
    }
}
