using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// CJ-P2-15: the model sends the "done" tool's "success" argument in several wire
/// forms (bool, "true"/"false" string case-insensitive, 1/0 number). The old
/// GetValue&lt;bool&gt;() threw InvalidOperationException on the string forms and the
/// session died with "Failed". These tests cover BOTH call sites: the tool-call
/// path (via a full session run) and the shared lenient parser (directly, which is
/// the same helper the line-mode path uses).
/// </summary>
public class PlannerSessionLenientSuccessTests
{
    private static PlannerSession NewSession(IPlannerClient provider, string replayPath)
        => new(
            PlannerConfig.CreateFake("test-model"),
            provider,
            new EmptyElementProvider(),
            new EmptyFrameProvider(),
            null,
            new RecordingDryRunExecutor(),
            replayPath);

    // ── Call site 1: the tool-call path (args["success"] inside RunTurnAsync) ──

    [Fact]
    public async Task ToolCallPath_StringSuccessTrue_CompletesSession()
    {
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var provider = new FakeProvider();
        provider.PushResponse(new FakeProviderResponse(
            content: "done",
            toolCalls: new[] { new ToolCall("call_1", "done", "{\"summary\": \"ok\", \"success\": \"true\"}") },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var session = NewSession(provider, replayPath);
        var result = await session.RunAsync("task");

        // Old behavior: InvalidOperationException -> Status.Failed with the exception
        // text as the error. Lenient parse: the string "true" succeeds the session.
        Assert.Equal(SessionStatus.Completed, result.Status);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task ToolCallPath_StringSuccessFalse_FailsSession()
    {
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var provider = new FakeProvider();
        provider.PushResponse(new FakeProviderResponse(
            content: "done",
            toolCalls: new[] { new ToolCall("call_1", "done", "{\"summary\": \"did not work\", \"success\": \"false\"}") },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var session = NewSession(provider, replayPath);
        var result = await session.RunAsync("task");

        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.Equal("did not work", result.Error);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // ── Call site 2 / shared helper: the lenient parser (used by both call sites) ──

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    public void ParseLenientBool_StringForms_ParseCaseInsensitively(string raw, bool expected)
    {
        Assert.Equal(expected, PlannerSession.ParseLenientBool(JsonValue.Create(raw)));
    }

    [Fact]
    public void ParseLenientBool_Booleans_Parse()
    {
        Assert.True(PlannerSession.ParseLenientBool(JsonValue.Create(true)));
        Assert.False(PlannerSession.ParseLenientBool(JsonValue.Create(false)));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(42, true)]
    public void ParseLenientBool_Numbers_ParseAsNonZero(int raw, bool expected)
    {
        Assert.Equal(expected, PlannerSession.ParseLenientBool(JsonValue.Create(raw)));
    }

    [Fact]
    public void ParseLenientBool_UnknownAndMissing_AreFalse()
    {
        Assert.False(PlannerSession.ParseLenientBool(null));
        Assert.False(PlannerSession.ParseLenientBool(JsonValue.Create("yes")));
        Assert.False(PlannerSession.ParseLenientBool(new JsonObject()));
        Assert.False(PlannerSession.ParseLenientBool(JsonValue.Create(""))); // empty string is not "true"
    }
}
