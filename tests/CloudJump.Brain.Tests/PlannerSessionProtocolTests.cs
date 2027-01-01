using System.Text.Json.Nodes;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.InstantCmds;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// CJ-P0-2 (chat history must follow the OpenAI tool protocol — the live root cause
/// of the "Cannot have 2 or more assistant messages at the end of the list" HTTP 400
/// from qwen4/llama.cpp), CJ-P1-3 (instant commands resolve a real element instead of
/// the always-invalid "#0") and CJ-P1-4 (per-action error recovery, bounded).
/// </summary>
public sealed class PlannerSessionProtocolTests
{
    /// <summary>Records the FULL message list of every provider request.</summary>
    private sealed class MessageRecordingClient : IPlannerClient
    {
        private readonly Queue<PlannerResponse> _responses = new();
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public MessageRecordingClient(params PlannerResponse[] responses)
        {
            foreach (var r in responses) _responses.Enqueue(r);
        }

        public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
        {
            Requests.Add(req.Messages);
            return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue()
                : new PlannerResponse("done", [new ToolCall("call_done", "done", "{\"summary\":\"ok\",\"success\":true}")], "stop", new Usage(1, 1)));
        }

        public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new ProviderCapabilities(true, false, null));
    }

    /// <summary>Executor that fails the first N calls with PlanExecutionException.</summary>
    private sealed class FailThenSucceedExecutor : IDryRunExecutor
    {
        private readonly int _failures;
        private readonly string _reason;
        public int Executed;

        public FailThenSucceedExecutor(int failures, string reason = "element #99 not found in the tree snapshot (3 elements); ref is stale or out of range")
            => (_failures, _reason) = (failures, reason);

        public Task<DryRunAction> ExecuteAsync(int turnNumber, string callId, string toolName,
            JsonObject arguments, string? elementRef, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Executed) <= _failures)
                throw new PlanExecutionException(_reason);
            return Task.FromResult(new DryRunAction
            {
                TurnNumber = turnNumber, ActionType = toolName, Parameters = arguments,
                ElementRef = elementRef, TimestampMs = 0, CallId = callId
            });
        }

        public IReadOnlyList<DryRunAction> GetRecordedActions() => [];
        public void Clear() { }
    }

    /// <summary>Executor that ALWAYS fails (bounded-retry test).</summary>
    private sealed class AlwaysFailingExecutor(string reason) : IDryRunExecutor
    {
        public Task<DryRunAction> ExecuteAsync(int turnNumber, string callId, string toolName,
            JsonObject arguments, string? elementRef, CancellationToken ct)
            => throw new PlanExecutionException(reason);

        public IReadOnlyList<DryRunAction> GetRecordedActions() => [];
        public void Clear() { }
    }

    private static PlannerConfig TestConfig() => new()
    {
        Provider = "fake:test-model",
        ModelOverride = "test-model",
        MaxTurns = 6,
        ReasoningEffort = "none",
        Temperature = 0.1f,
        MaxTokens = 256
    };

    private static string TempReplayPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "replay.jsonl");
    }

    private static PlannerResponse ToolCallResponse(string id, string name, string args, string content = "") =>
        new(content, [new ToolCall(id, name, args)], "tool_calls", new Usage(1, 1));

    private static PlannerResponse DoneResponse() =>
        new("", [new ToolCall("call_done", "done", "{\"summary\":\"ok\",\"success\":true}")], "stop", new Usage(1, 1));

    // ── CJ-P0-2 ──

    [Fact]
    public async Task History_ToolCallTurn_ProducesProtocolCorrectMessages()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            ToolCallResponse("call_1", "click", "{\"element\":\"#1\"}"),
            DoneResponse());
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        var result = await session.RunAsync("click the thing");

        Assert.Equal(SessionStatus.Completed, result.Status);

        // Second request (turn 2): system, user(t1 no img), assistant(t1 + tool_calls),
        // tool(t1 result), user(t2) — NEVER two consecutive trailing assistants.
        var history = client.Requests[1];
        Assert.Equal(5, history.Count);
        Assert.Equal(MessageRole.System, history[0].Role);
        Assert.Equal(MessageRole.User, history[1].Role);

        var assistant = history[2];
        Assert.Equal(MessageRole.Assistant, assistant.Role);
        Assert.NotNull(assistant.ToolCalls);
        Assert.Single(assistant.ToolCalls!);
        Assert.Equal("call_1", assistant.ToolCalls![0].Id);
        Assert.Equal("click", assistant.ToolCalls![0].Name);

        var toolResult = history[3];
        Assert.Equal(MessageRole.Tool, toolResult.Role);
        Assert.Equal("call_1", toolResult.ToolCallId);
        Assert.Contains("ok", toolResult.Content);

        // Last message is the NEW user turn — never a second trailing assistant.
        Assert.Equal(MessageRole.User, history[^1].Role);
    }

    [Fact]
    public async Task History_AssistantMessageWithToolCallsAddedEvenWhenContentEmpty()
    {
        // The normal tool-call shape is content="" — the assistant turn must still be
        // recorded WITH its tool_calls (the old code skipped it entirely).
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            ToolCallResponse("call_1", "click", "{\"element\":\"#1\"}", content: ""),
            DoneResponse());
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        await session.RunAsync("click");

        var history = client.Requests[1];
        // history = [system, user(t1 no img), assistant(t1), tool(t1), user(t2)]
        var assistant = history[2];
        Assert.Equal(MessageRole.Assistant, assistant.Role);
        Assert.NotNull(assistant.ToolCalls);
        Assert.Equal("call_1", assistant.ToolCalls![0].Id);
    }

    [Fact]
    public async Task History_NewUserMessageAppendedPerTurn_OldImagesDropped()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            ToolCallResponse("call_1", "click", "{\"element\":\"#1\"}"),
            ToolCallResponse("call_2", "click", "{\"element\":\"#2\"}"),
            DoneResponse());
        var frameProvider = new FixedFrameProvider("data:image/png;base64,AAAAFRAME");
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            frameProvider, null, new RecordingDryRunExecutor(), replayPath);

        await session.RunAsync("multi-turn task");

        // Turn 2 history: user(t1, image stripped), assistant, tool, user(t2, image)
        var history = client.Requests[1];
        var users = history.Where(m => m.Role == MessageRole.User).ToList();
        Assert.Equal(2, users.Count);
        Assert.Null(users[0].ImageDataUri);    // older turn's image dropped
        Assert.NotNull(users[1].ImageDataUri); // latest turn keeps the frame

        // Turn 3 history: t1 and t2 images stripped, only t3 has frame
        var history3 = client.Requests[2];
        var users3 = history3.Where(m => m.Role == MessageRole.User).ToList();
        Assert.Equal(3, users3.Count);
        Assert.Null(users3[0].ImageDataUri);
        Assert.Null(users3[1].ImageDataUri);
        Assert.NotNull(users3[2].ImageDataUri);
    }

    // ── CJ-P1-4 ──

    [Fact]
    public async Task FailedAction_ReturnedAsToolResult_ModelRecovers()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            ToolCallResponse("call_1", "click", "{\"element\":\"#99\"}"),
            ToolCallResponse("call_2", "click", "{\"element\":\"#1\"}"),
            DoneResponse());
        // First action fails, then the corrected call succeeds, then done.
        var executor = new FailThenSucceedExecutor(failures: 1);
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, executor, replayPath);

        var result = await session.RunAsync("click something");

        // The session did NOT die on the failed action — the model recovered.
        Assert.Equal(SessionStatus.Completed, result.Status);

        var history = client.Requests[1];
        var toolResult = history.First(m => m.Role == MessageRole.Tool && m.ToolCallId == "call_1");
        Assert.StartsWith("error:", toolResult.Content);
        Assert.Contains("stale or out of range", toolResult.Content);
    }

    [Fact]
    public async Task ConsecutiveFailedActions_Bounded_SessionFails()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            ToolCallResponse("call_1", "click", "{\"element\":\"#99\"}"),
            ToolCallResponse("call_2", "click", "{\"element\":\"#99\"}"),
            ToolCallResponse("call_3", "click", "{\"element\":\"#99\"}"));
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new AlwaysFailingExecutor("element #99 not found"), replayPath);

        var result = await session.RunAsync("impossible task");

        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.Contains("consecutive failed actions", result.Error);

        var events = await ReplayReader.ReadAllAsync(replayPath);
        Assert.Contains(events, e => e is DoneEvent { Success: false, Summary: var s } && s!.Contains("consecutive failed actions"));
    }

    [Fact]
    public async Task SafetyVeto_EndsSessionImmediately()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            ToolCallResponse("call_1", "click", "{\"element\":\"#1\"}"));
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new AlwaysFailingExecutor("safety gate vetoed click: user declined"), replayPath);

        var result = await session.RunAsync("click something");

        // A veto is a human/safety decision: fail-closed, no model retry.
        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.Contains("Session stopped", result.Error);
        Assert.Single(client.Requests); // no second turn offered
    }

    [Fact]
    public async Task UnparseableReplies_BoundedWithNudge()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(
            new PlannerResponse("I am thinking about it...", null, "stop", new Usage(1, 1)),
            new PlannerResponse("Still thinking...", null, "stop", new Usage(1, 1)),
            new PlannerResponse("Hmm...", null, "stop", new Usage(1, 1)));
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        var result = await session.RunAsync("do something");

        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.Contains("no tool call and no parseable action", result.Error);

        // A nudge was appended after the first unparseable reply.
        var history = client.Requests[1];
        Assert.Contains(history, m => m.Role == MessageRole.User && m.Content.Contains("Respond with exactly one tool call"));
    }

    // ── CJ-P1-3 ──

    [Fact]
    public async Task InstantCommands_TargetFocusedElement_NeverIndexZero()
    {
        var replayPath = TempReplayPath();
        var client = new MessageRecordingClient(DoneResponse());
        var matcher = new TestInstantCommandMatcher(InstantCommandKind.Click);
        var executor = new RecordingDryRunExecutor();
        var session = new PlannerSession(TestConfig(), client, new EmptyElementProvider(),
            new EmptyFrameProvider(), matcher, executor, replayPath);

        var result = await session.RunAsync("click");

        Assert.Equal(SessionStatus.Completed, result.Status);
        var action = Assert.Single(result.Actions);
        Assert.Equal("#focus", action.ElementRef); // never "#0" (always rejected by RequireElement)
    }
}

/// <summary>Frame provider returning a fixed data-URI (for the vision history tests).</summary>
public sealed class FixedFrameProvider : IFrameProvider
{
    private readonly string _dataUri;
    public FixedFrameProvider(string dataUri) => _dataUri = dataUri;
    public Task<string?> GetLatestFrameAsync(CancellationToken ct) => Task.FromResult<string?>(_dataUri);
    public Task<FrameMetadata?> GetFrameMetadataAsync(CancellationToken ct) => Task.FromResult<FrameMetadata?>(null);
}
