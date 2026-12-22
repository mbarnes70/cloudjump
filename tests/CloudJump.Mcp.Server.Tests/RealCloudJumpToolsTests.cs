using System.Text.Json;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Mcp;
using CloudJump.Mcp.Server;
using CloudJump.Mcp.Server.Tools;
using CloudJump.Mcp.Session;
using CloudJump.Safety;
using Xunit;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// Tests for the real CloudJump MCP tools (task.start, task.status, task.stop, session.list).
/// These tests verify the safety model enforcement and gate integration.
/// </summary>
public class RealCloudJumpToolsTests
{
    private static McpSessionManager CreateSessionManager()
    {
        var safetyConfig = new SafetyConfig();
        var plannerConfig = PlannerConfig.CreateFake();
        var plannerClient = new FakeProvider();
        return new McpSessionManager(
            safetyConfig,
            plannerClient,
            plannerConfig,
            elementProvider: null,
            frameProvider: null,
            instantMatcher: null);
    }

    private static async Task<ServerHarness> HarnessAsync(params IMcpTool[] tools)
    {
        return await ServerHarness.CreateAsync(tools);
    }

    private static string Initialize(int id)
    {
        return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{\"name\":\"test\",\"version\":\"0.0.1\"}}}";
    }

    private static string ToolCall(int id, string name, string? argsJson = null)
    {
        if (argsJson is null)
            return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\"}}";
        return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + argsJson + "}}";
    }

    private static JsonElement E(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static string ContentText(JsonElement response)
    {
        return response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    // --- tool.start tests -------------------------------------------------------

    [Fact]
    public async Task TaskStart_DryRun_ReturnsSessionId()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"Open notepad","mode":"dry-run"}"""));

        string content = ContentText(E(response));
        var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("sessionId", out JsonElement sessionId));
        Assert.False(sessionId.GetString()!.Length == 0);
        Assert.Equal("Open notepad", root.GetProperty("taskText").GetString());
        Assert.Equal("DryRun", root.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task TaskStart_Background_ReturnsSessionId()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"Click button A","mode":"background"}"""));

        string content = ContentText(E(response));
        var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("sessionId", out JsonElement sessionId));
        Assert.False(sessionId.GetString()!.Length == 0);
        Assert.Equal("Click button A", root.GetProperty("taskText").GetString());
        Assert.Equal("Background", root.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task TaskStart_DriveMode_ReturnsError()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        // Drive is NOT allowed in v1.0 (safety boundary)
        string response = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"Click button A","mode":"drive"}"""));

        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("not supported", ContentText(E(response)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TaskStart_MissingTaskText_ReturnsError()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.start",
            """{"mode":"dry-run"}"""));

        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task TaskStart_MissingMode_ReturnsError()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"test"}"""));

        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task TaskStart_InvalidMode_ReturnsError()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"test","mode":"invalid"}"""));

        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("Unknown mode", ContentText(E(response)));
    }

    // --- task.status tests ----------------------------------------------------

    [Fact]
    public async Task TaskStatus_ExistingSession_ReturnsState()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        // Start a session
        string startResponse = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"Click button","mode":"dry-run"}"""));
        string sessionId = ExtractSessionId(ContentText(E(startResponse)));

        // Check status
        string statusResponse = await h.SendAsync(ToolCall(3, "task.status",
            "{\"sessionId\":\"" + sessionId + "\"}"));

        string content = ContentText(E(statusResponse));
        var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("sessionId", out JsonElement actualSessionId));
        Assert.Equal(sessionId, actualSessionId.GetString());
        Assert.Equal("DryRun", root.GetProperty("mode").GetString());
        Assert.True(root.TryGetProperty("state", out _));
    }

    [Fact]
    public async Task TaskStatus_UnknownSession_ReturnsError()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.status",
            """{"sessionId":"nonexistent"}"""));

        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("not found", ContentText(E(response)), StringComparison.OrdinalIgnoreCase);
    }

    // --- task.stop tests ------------------------------------------------------

    [Fact]
    public async Task TaskStop_ExistingSession_StopsAndReturnsConfirmation()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        // Start a session
        string startResponse = await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"Click button","mode":"dry-run"}"""));
        string sessionId = ExtractSessionId(ContentText(E(startResponse)));

        // Stop the session
        string stopResponse = await h.SendAsync(ToolCall(3, "task.stop",
            "{\"sessionId\":\"" + sessionId + "\"}"));

        string content = ContentText(E(stopResponse));
        Assert.Contains("\"stopped\":true", content);  // stopped = true
    }

    [Fact]
    public async Task TaskStop_UnknownSession_ReturnsError()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "task.stop",
            """{"sessionId":"nonexistent"}"""));

        JsonElement result = E(response).GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("not found", ContentText(E(response)), StringComparison.OrdinalIgnoreCase);
    }

    // --- session.list tests ---------------------------------------------------

    [Fact]
    public async Task SessionList_NoSessions_ReturnsEmptyArray()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        string response = await h.SendAsync(ToolCall(2, "session.list", null));

        var content = ContentText(E(response));
        var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        Assert.Equal(0, root.GetProperty("count").GetInt32());
        var sessions = root.GetProperty("sessions");
        Assert.Equal(0, sessions.GetArrayLength());
    }

    [Fact]
    public async Task SessionList_WithSessions_ReturnsAllSessions()
    {
        var sm = CreateSessionManager();
        var h = await HarnessAsync(
            new EchoTool(),
            new TaskStartTool(sm),
            new TaskStatusTool(sm),
            new TaskStopTool(sm),
            new SessionListTool(sm));

        await h.SendAsync(Initialize(1));

        // Start two sessions
        await h.SendAsync(ToolCall(2, "task.start",
            """{"taskText":"Task 1","mode":"dry-run"}"""));
        await h.SendAsync(ToolCall(3, "task.start",
            """{"taskText":"Task 2","mode":"dry-run"}"""));

        // List sessions
        string response = await h.SendAsync(ToolCall(4, "session.list", null));

        var content = ContentText(E(response));
        var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        Assert.Equal(2, root.GetProperty("count").GetInt32());
        var sessions = root.GetProperty("sessions");
        Assert.Equal(2, sessions.GetArrayLength());
    }

    // --- helper methods -------------------------------------------------------

    private static string ExtractSessionId(string json)
    {
        var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("sessionId").GetString()!;
    }
}