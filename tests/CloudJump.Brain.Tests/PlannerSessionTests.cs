using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using CloudJump.InstantCmds;
using Xunit;

namespace CloudJump.Brain.Tests;

public class PlannerSessionTests
{
    [Fact]
    public async Task HappyPath_FakeReturns_Click_Type_Done_SessionCompleted()
    {
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "{\"action\": \"click\"}",
            toolCalls: new[]
            {
                new ToolCall("call_1", "click", "{\"element\": \"#0\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(10, 20)));

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "{\"action\": \"type\"}",
            toolCalls: new[]
            {
                new ToolCall("call_2", "type", "{\"element\": \"#0\", \"text\": \"hello\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(5, 10)));

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "Task completed successfully",
            toolCalls: new[]
            {
                new ToolCall("call_3", "done", "{\"summary\": \"Typed hello\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(2, 5)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Click element and type hello", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(3, result.Actions.Count);
        Assert.Equal(3, executor.GetRecordedActions().Count);
        Assert.Equal("click", result.Actions[0].ActionType);
        Assert.Equal("type", result.Actions[1].ActionType);
        Assert.Equal("done", result.Actions[2].ActionType);

        Assert.True(File.Exists(replayPath));
        await Task.Delay(50);
        
        var events = await ReplayReader.ReadAllAsync(replayPath);
        Assert.True(events.Count > 0);

        // Debug: print all event types
        var eventTypes = events.Select(e => e.GetType().Name).ToList();
        
        Assert.Contains(events, e => e is SessionStartEvent);
        Assert.Contains(events, e => e is SessionEndEvent { Status: SessionStatus.Completed });

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task PlannerRequest_ContainsTaskAndElements_AsUserMessage()
    {
        // Regression: PlannerSession built the user prompt (task + UI element list) but
        // never added it to the messages it sent, so the model only received the system
        // prompt. Surfaced by the live-check harness, whose ScriptedPlannerClient reads
        // req.Messages.Last(m => m.Role == MessageRole.User).Content as the element list.
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: string.Empty,
            toolCalls: new[]
            {
                new ToolCall("call_1", "click", "{\"element\": \"#0\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(1, 2)));

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done",
            toolCalls: new[]
            {
                new ToolCall("call_2", "done", "{\"summary\": \"ok\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var elements = new FixedElementProvider("#1 Edit \"Text Editor\" [id=1513]");
        var executor = new RecordingDryRunExecutor();
        var session = new PlannerSession(config, fakeProvider, elements, new EmptyFrameProvider(), null, executor, replayPath);

        var result = await session.RunAsync("Open Notepad and type hello", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.Completed, result.Status);
        var recorded = fakeProvider.GetRecordedRequests();
        Assert.True(recorded.Count >= 1);

        // The first provider call must carry the task and the element list, so the
        // planner (and the real API client) actually sees what it is supposed to act on.
        var firstRequest = recorded[0].Message;
        Assert.Contains("TASK: Open Notepad and type hello", firstRequest);
        Assert.Contains("#1 Edit", firstRequest);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task InstantCommand_ShortCircuit_BypassesModel()
    {
        var config = PlannerConfig.CreateFake();
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "Task done",
            toolCalls: new[]
            {
                new ToolCall("call_1", "done", "{\"summary\": \"All done\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var matcher = new TestInstantCommandMatcher(InstantCommandKind.NextTab);
        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, matcher, executor, replayPath);

        var result = await session.RunAsync("next tab", targetApp: null, CancellationToken.None);

        // Provider called only once (turn 2), NOT on turn 1 where instant command matched
        Assert.Equal(1, fakeProvider.RecordedRequestsCount);
        
        // Session completed with 2 actions: press (instant) + done (turn 2)
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Equal(2, result.Actions.Count);
        Assert.Equal("press", result.Actions[0].ActionType);
        Assert.Equal("done", result.Actions[1].ActionType);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task LineMode_Fallback_ParsesClickStyleOutput()
    {
        var config = PlannerConfig.CreateFake();
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        // First response: line-mode click (no toolCalls)
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "click #3",
            toolCalls: null,
            finishReason: "stop",
            usage: new Usage(5, 10)));

        // Second response: done tool
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"Completed action\" true",
            toolCalls: new[]
            {
                new ToolCall("call_1", "done", "{\"summary\": \"Completed action\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(2, 3)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Click the third element", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Equal(2, result.Actions.Count);
        Assert.Equal("click", result.Actions[0].ActionType);
        Assert.Equal("done", result.Actions[1].ActionType);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task MaxTurnsLimit_EndsSession()
    {
        var config = new PlannerConfig
        {
            Provider = "fake:test",
            ModelOverride = "test-model",
            MaxTurns = 3,
            ReasoningEffort = "none",
            Temperature = 0.1f,
            MaxTokens = 256
        };
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        for (int i = 0; i < 10; i++)
        {
            fakeProvider.PushResponse(new FakeProviderResponse(
                content: "Continuing...",
                toolCalls: null,
                finishReason: "stop",
                usage: new Usage(5, 10)));
        }

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Task that never completes", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.MaxTurnsExceeded, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("exceeded", result.Error);

        var events = await ReplayReader.ReadAllAsync(replayPath);
        Assert.Contains(events, e => e is SessionEndEvent { Status: SessionStatus.MaxTurnsExceeded });

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task ProviderFailure_Handled_Gracefully()
    {
        var config = PlannerConfig.CreateFake();
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FailingFakeProvider();

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Task that causes provider failure", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);

        var events = await ReplayReader.ReadAllAsync(replayPath);
        Assert.Contains(events, e => e is SessionEndEvent { Status: SessionStatus.Failed });

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task ReasoningEffort_None_InDefaultConfig()
    {
        var config = PlannerConfig.CreateFake();
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"done\" true",
            toolCalls: new[]
            {
                new ToolCall("call_1", "done", "{\"summary\": \"done\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        await session.RunAsync("Test", targetApp: null, CancellationToken.None);

        Assert.Equal(1, fakeProvider.RecordedRequestsCount);
        Assert.Equal("none", config.ReasoningEffort);
        Assert.Equal("none", config.GetEffectiveReasoningEffort());

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task DeepThink_ChangesReasoningEffort()
    {
        var config = new PlannerConfig
        {
            Provider = "fake:test",
            ModelOverride = "test-model",
            MaxTurns = 25,
            ReasoningEffort = "none",
            DeepThinkLevel = 2,
            Temperature = 0.1f,
            MaxTokens = 2048
        };
        Assert.Equal("high", config.GetEffectiveReasoningEffort());

        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"done\" true",
            toolCalls: new[]
            {
                new ToolCall("call_1", "done", "{\"summary\": \"done\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        await session.RunAsync("Test", targetApp: null, CancellationToken.None);

        Assert.Equal("high", config.GetEffectiveReasoningEffort());

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task ReplayLog_Contains_AllEvents()
    {
        var config = PlannerConfig.CreateFake();
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "{\"action\": \"click\"}",
            toolCalls: new[]
            {
                new ToolCall("call_1", "click", "{\"element\": \"#0\"}")
            },
            finishReason: "stop",
            usage: new Usage(5, 10)));

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"task complete\" true",
            toolCalls: new[]
            {
                new ToolCall("call_2", "done", "{\"summary\": \"task complete\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(2, 3)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Complete task", targetApp: null, CancellationToken.None);

        await Task.Delay(50);
        
        var events = await ReplayReader.ReadAllAsync(replayPath);

        var startEvents = events.OfType<SessionStartEvent>().ToList();
        var endEvents = events.OfType<SessionEndEvent>().ToList();
        var toolCallEvents = events.OfType<ToolCallEvent>().ToList();
        var actionEvents = events.OfType<DryRunActionEvent>().ToList();
        var doneEvents = events.OfType<DoneEvent>().ToList();
        var telemetryEvents = events.OfType<TelemetryTickEvent>().ToList();

        Assert.Single(startEvents);
        Assert.Single(endEvents);
        Assert.Equal(2, toolCallEvents.Count);
        Assert.Equal(2, actionEvents.Count);
        Assert.Single(doneEvents);
        Assert.True(telemetryEvents.Count >= 2);
    }
}

// Helper: element provider returning a fixed, distinctive element list (regression test)
public sealed class FixedElementProvider : IElementProvider
{
    private readonly string _list;
    public FixedElementProvider(string list) => _list = list;
    public Task<string> GetElementListAsync(CancellationToken ct) => Task.FromResult(_list);
    public Task<int> GetElementCountAsync(CancellationToken ct) => Task.FromResult(0);
}

// Helper: Test instant command matcher
public class TestInstantCommandMatcher : IInstantCommandMatcher
{
    private readonly InstantCommand _matchedCommand;
    private bool _matched;

    public TestInstantCommandMatcher(InstantCommandKind kind)
    {
        _matchedCommand = new InstantCommand
        {
            Kind = kind,
            Direction = kind == InstantCommandKind.ScrollUp || kind == InstantCommandKind.ScrollDown ? ScrollDirection.Down : default,
            ScrollCount = 3,
            Key = kind == InstantCommandKind.PressKey ? KeyName.Enter : default,
            Modifiers = ModifierMask.None,
            Text = kind == InstantCommandKind.TypeText ? "test" : null
        };
    }

    public bool TryMatch(string text, out InstantCommand? cmd)
    {
        cmd = null;
        if (!_matched && !string.IsNullOrWhiteSpace(text))
        {
            cmd = _matchedCommand;
            _matched = true;
            return true;
        }
        return false;
    }

    public void Reset() => _matched = false;
}

// Helper: Failing provider for error handling test
public class FailingFakeProvider : IPlannerClient
{
    public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
    {
        return Task.FromException<PlannerResponse>(new InvalidOperationException("Simulated provider failure"));
    }

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
    {
        return Task.FromResult(new ProviderCapabilities(supportsTools: true, supportsVision: false, contextWindow: null));
    }
}