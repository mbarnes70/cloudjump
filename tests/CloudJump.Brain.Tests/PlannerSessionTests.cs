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

        // The instant command handles the whole task: the provider is never called.
        Assert.Equal(0, fakeProvider.RecordedRequestsCount);

        // Session ends immediately with the single instant action (old behavior
        // continued into model turns after the instant command; fixed GEM-P1-1).
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Single(result.Actions);
        Assert.Equal("press", result.Actions[0].ActionType);

        // Replay log carries a DoneEvent for the instant command.
        await Task.Delay(50);
        var events = await ReplayReader.ReadAllAsync(replayPath);
        Assert.Contains(events, e => e is DoneEvent { Success: true });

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

    // GEM-P1-1 fix 3: the system prompt must be mode-aware — it must never claim
    // DRY-RUN while the session runs in a live mode.
    [Theory]
    [InlineData(CloudJump.Core.Settings.SessionMode.DryRun)]
    [InlineData(CloudJump.Core.Settings.SessionMode.Guide)]
    [InlineData(CloudJump.Core.Settings.SessionMode.Background)]
    [InlineData(CloudJump.Core.Settings.SessionMode.Drive)]
    public void BuildSystemPrompt_IsModeAware_NeverClaimsDryRunInLiveModes(CloudJump.Core.Settings.SessionMode mode)
    {
        var prompt = PlannerPrompts.BuildSystemPrompt(mode);

        if (mode == CloudJump.Core.Settings.SessionMode.DryRun)
        {
            Assert.Contains("DRY-RUN", prompt);
        }
        else
        {
            // Live modes must name their own mode and never claim DRY-RUN.
            Assert.DoesNotContain("DRY-RUN", prompt);
            Assert.Contains(mode.ToString().ToUpperInvariant(), prompt);
        }

        // All modes describe honest execution semantics.
        if (mode is CloudJump.Core.Settings.SessionMode.Background or CloudJump.Core.Settings.SessionMode.Drive)
        {
            Assert.Contains("Real actions ARE executed", prompt);
        }
        else
        {
            Assert.DoesNotContain("Real actions ARE executed", prompt);
            // Dry-run explicitly states nothing is sent; Guide states it never acts.
            Assert.Contains(mode == CloudJump.Core.Settings.SessionMode.Guide ? "never acts" : "NO real clicks", prompt);
        }
    }

    // GEM-P1-1 fix 3: the session must send the mode-aware prompt it builds.
    [Fact]
    public async Task SystemPrompt_SentToProvider_ReflectsSessionMode()
    {
        var config = PlannerConfig.CreateFake();
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var systemMessages = new List<string>();
        var recordingProvider = new SystemRecordingProvider(systemMessages, new PlannerResponse(
            "done", new[] { new ToolCall("call_1", "done", "{\"summary\": \"ok\", \"success\": true}") }, "stop", new Usage(1, 2)));

        var session = new PlannerSession(config, recordingProvider, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath,
            CloudJump.Core.Settings.SessionMode.Background);

        await session.RunAsync("Do the thing", targetApp: null, CancellationToken.None);

        Assert.Single(systemMessages);
        Assert.Contains("MODE: BACKGROUND", systemMessages[0]);
        Assert.DoesNotContain("DRY-RUN", systemMessages[0]);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // ── CR-V2 F1: cancelled sessions must still record session_end + dispose the replay writer ──

    [Fact]
    public async Task RunAsync_AlreadyCancelled_RecordsSessionEnd_AndDisposesReplayWriter()
    {
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();
        var session = new PlannerSession(config, fakeProvider, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // cancel before the session even starts

        var result = await session.RunAsync("doomed task", null, cts.Token);

        Assert.Equal(SessionStatus.Cancelled, result.Status);
        Assert.Equal("Session cancelled", result.Error);

        // session_end must exist even though the session was cancelled, and the replay
        // file handle must be released — File.Delete throws IOException on Windows while
        // a handle is still open, so this doubles as the leak assertion.
        var ends = await ReplayReader.ReadAllAsync<SessionEndEvent>(replayPath);
        Assert.Single(ends);
        Assert.Equal(SessionStatus.Cancelled, ends[0].Status);

        File.Delete(replayPath);
        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir);
    }

    [Fact]
    public async Task RunAsync_CancelledDuringTurn_RecordsSessionEnd_AndDisposesReplayWriter()
    {
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedProvider = new GatedFakeProvider(new FakeProviderResponse(
            content: "done",
            toolCalls: new[] { new ToolCall("call_1", "done", "{\"summary\": \"ok\", \"success\": true}") },
            finishReason: "stop",
            usage: new Usage(1, 2)), gate.Task);

        var session = new PlannerSession(config, gatedProvider, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        using var cts = new CancellationTokenSource();
        var run = session.RunAsync("slow task", null, cts.Token);

        // Wait until the provider is mid-call, then cancel and release the gate: the
        // response arrives on a cancelled token, so the replay write inside the turn
        // throws OperationCanceledException and RunAsync must land in its cancel path.
        await gatedProvider.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        gate.SetResult();

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionStatus.Cancelled, result.Status);

        var starts = await ReplayReader.ReadAllAsync<SessionStartEvent>(replayPath);
        var ends = await ReplayReader.ReadAllAsync<SessionEndEvent>(replayPath);
        Assert.Single(starts);
        Assert.Single(ends);
        Assert.Equal(SessionStatus.Cancelled, ends[0].Status);

        File.Delete(replayPath); // would throw IOException if the writer had leaked
        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir);
    }

    // ── CR-V2 F10: model ID must come from ProviderString.Parse, not Split(':')[1] ──

    [Fact]
    public async Task RunAsync_ProviderWithColonInModel_RecordsFullModelId()
    {
        // "openai-compatible:http://host:8081/v1" — Split(':')[1] used to truncate this
        // to "http"; ProviderString.Parse yields the full remainder.
        var config = new PlannerConfig { Provider = "openai-compatible:http://host:8081/v1" };
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done",
            toolCalls: new[] { new ToolCall("call_1", "done", "{\"summary\": \"ok\", \"success\": true}") },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var session = new PlannerSession(config, fakeProvider, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        var result = await session.RunAsync("probe task");

        Assert.Equal(SessionStatus.Completed, result.Status);

        var starts = await ReplayReader.ReadAllAsync<SessionStartEvent>(replayPath);
        var requests = await ReplayReader.ReadAllAsync<TurnRequestEvent>(replayPath);
        Assert.Single(starts);
        Assert.Equal("http://host:8081/v1", starts[0].Model);
        Assert.Single(requests);
        Assert.Equal("http://host:8081/v1", requests[0].Model);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task RunAsync_VendorPrefixedProvider_StillResolvesModelAfterColon()
    {
        // Regression guard: the common "fake:test-model" shape must keep working.
        var config = new PlannerConfig { Provider = "fake:test-model" };
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done",
            toolCalls: new[] { new ToolCall("call_1", "done", "{\"summary\": \"ok\", \"success\": true}") },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var session = new PlannerSession(config, fakeProvider, new EmptyElementProvider(),
            new EmptyFrameProvider(), null, new RecordingDryRunExecutor(), replayPath);

        await session.RunAsync("probe task");

        var starts = await ReplayReader.ReadAllAsync<SessionStartEvent>(replayPath);
        Assert.Equal("test-model", starts[0].Model);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}

// Helper: records system messages from the session so the prompt can be asserted verbatim.
public sealed class SystemRecordingProvider : IPlannerClient
{
    private readonly List<string> _systemMessages;
    private readonly PlannerResponse _response;

    public SystemRecordingProvider(List<string> systemMessages, PlannerResponse response)
    {
        _systemMessages = systemMessages;
        _response = response;
    }

    public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
    {
        foreach (var m in req.Messages.Where(m => m.Role == MessageRole.System))
        {
            _systemMessages.Add(m.Content);
        }
        return Task.FromResult(_response);
    }

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
        => Task.FromResult(new ProviderCapabilities(supportsTools: true, supportsVision: false, contextWindow: null));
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

// Helper: CR-V2 F1 — gated provider for deterministic cancellation tests. Signals that it
// entered CompleteAsync, then blocks on the supplied gate task (NOT tied to the
// cancellation token, so the test controls the exact cancel-vs-return ordering).
public class GatedFakeProvider : IPlannerClient
{
    private readonly FakeProviderResponse _response;
    private readonly Task _gate;
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public GatedFakeProvider(FakeProviderResponse response, Task gate)
    {
        _response = response;
        _gate = gate;
    }

    public Task Entered => _entered.Task;
    public int CallCount => Volatile.Read(ref _calls);

    public async Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        _entered.TrySetResult();
        await _gate;
        return new PlannerResponse(_response.Content, _response.ToolCalls, _response.FinishReason, _response.Usage);
    }

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
        => Task.FromResult(new ProviderCapabilities(supportsTools: true, supportsVision: false, contextWindow: 4096));
}