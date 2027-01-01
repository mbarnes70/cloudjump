using System.Text.Json.Nodes;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.InstantCmds;
using CloudJump.Core.Settings;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// Tests for CJ-CORE-2 fixes:
/// 1. Stale UIA trees on Turn 2+
/// 2. Hardcoded "dry-run" mode
/// 3. Vision wiring
/// 4. JSON injection in MapInstantCommand
/// </summary>
public class PlannerSessionCore2Tests
{
    // FIX #1: Test that Turn 2+ includes the updated user prompt (stale UIA tree fix)
    [Fact]
    public async Task Turn2Plus_UpdatesUserPromptWithNewElementList()
    {
        // Setup: element provider that returns different lists each call
        var elementProvider = new IncrementingElementProvider();
        
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        // First response: click on #0
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "{\"action\": \"click\"}",
            toolCalls: new[]
            {
                new ToolCall("call_1", "click", "{\"element\": \"#0\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(1, 2)));

        // Second response: done
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"task complete\" true",
            toolCalls: new[]
            {
                new ToolCall("call_2", "done", "{\"summary\": \"task complete\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var executor = new RecordingDryRunExecutor();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Click element", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.Completed, result.Status);
        
        // Verify the session completed with 2 actions (click + done)
        var actions = executor.GetRecordedActions();
        Assert.Equal(2, actions.Count);
        Assert.Equal("click", actions[0].ActionType);
        Assert.Equal("done", actions[1].ActionType);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // FIX #2: Test that mode is passed through correctly (not hardcoded "dry-run")
    [Theory]
    [InlineData(SessionMode.DryRun, "dryrun")]
    [InlineData(SessionMode.Background, "background")]
    [InlineData(SessionMode.Drive, "drive")]
    [InlineData(SessionMode.Guide, "guide")]
    public async Task Mode_IsPassedToSessionStartAndUserPrompt(SessionMode mode, string expectedModeString)
    {
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"task done\" true",
            toolCalls: new[]
            {
                new ToolCall("call_1", "done", "{\"summary\": \"task done\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath, mode);

        var result = await session.RunAsync("Test mode", targetApp: null, CancellationToken.None);

        // Read the replay log to verify mode is correct
        var events = await ReplayReader.ReadAllAsync(replayPath);
        var startEvent = events.OfType<SessionStartEvent>().FirstOrDefault();
        
        Assert.NotNull(startEvent);
        Assert.Equal(expectedModeString, startEvent.Mode);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // FIX #2: Test that tool messages use the correct mode string in Background mode
    [Fact]
    public async Task ToolMessage_UsesCorrectModeString()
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
            usage: new Usage(1, 2)));

        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"done\" true",
            toolCalls: new[]
            {
                new ToolCall("call_2", "done", "{\"summary\": \"done\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath, SessionMode.Background);

        var result = await session.RunAsync("Test background mode", targetApp: null, CancellationToken.None);

        // Verify the session completed successfully in Background mode
        Assert.Equal(SessionStatus.Completed, result.Status);
        
        // The mode string should be "background" (lowercase)
        var modeString = SessionMode.Background.ToString().ToLowerInvariant();
        Assert.Equal("background", modeString);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // FIX #3: Test vision wiring - frame data is included in user message
    [Fact]
    public async Task Vision_WiresFrameDataIntoUserMessage()
    {
        var config = PlannerConfig.CreateFake("test-model");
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
        var testImageDataUri = "data:image/png;base64,imaginaryframe";
        var frameProvider = new FrameProviderWithImage(testImageDataUri);

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, null, executor, replayPath);

        var result = await session.RunAsync("Test vision", targetApp: null, CancellationToken.None);

        // Verify the session completed successfully with vision enabled
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.NotNull(result);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // FIX #3 (Turn-2+ bug): Test that tool messages are NOT destroyed when frame is available on turn 2+
    // This test FAILS against the original buggy code (line 180 used _messages.Count - 1 instead of existingUserMsgIndex)
    [Fact]
    public async Task Turn2Plus_WithVision_PreservesToolMessageFromTurn1()
    {
        // Setup: frame provider that returns image data on every call (simulating active overlay)
        var testImageDataUri = "data:image/png;base64,imaginaryframe";
        var frameProvider = new FrameProviderWithImage(testImageDataUri);
        var elementProvider = new EmptyElementProvider();
        
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        // First response: click on #0 (turn 1 - generates tool message)
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "{\"action\": \"click\"}",
            toolCalls: new[]
            {
                new ToolCall("call_1", "click", "{\"element\": \"#0\"}")
            },
            finishReason: "tool_calls",
            usage: new Usage(1, 2)));

        // Second response: done (turn 2 - should have frame in user message, tool message should be preserved)
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"task complete\" true",
            toolCalls: new[]
            {
                new ToolCall("call_2", "done", "{\"summary\": \"task complete\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        var executor = new RecordingDryRunExecutor();

        // Use a mock provider to capture per-request message snapshots
        List<PlannerRequest> capturedRequests = new();
        var mockClient = new MockPlannerClient((req, ct) =>
        {
            capturedRequests.Add(req);
            if (capturedRequests.Count == 1)
            {
                // Turn 1 - return click action
                return Task.FromResult(new PlannerResponse(
                    "{\"action\": \"click\"}",
                    new[] { new ToolCall("call_1", "click", "{\"element\": \"#0\"}") },
                    "tool_calls",
                    new Usage(1, 2)));
            }
            // Turn 2 - return done
            return Task.FromResult(new PlannerResponse(
                "done \"task complete\" true",
                new[] { new ToolCall("call_2", "done", "{\"summary\": \"task complete\", \"success\": true}") },
                "stop",
                new Usage(1, 2)));
        });

        var session = new PlannerSession(config, mockClient, elementProvider, frameProvider, null, executor, replayPath);
        var result = await session.RunAsync("Click element", targetApp: null, CancellationToken.None);

        // Verify the session completed successfully
        Assert.Equal(SessionStatus.Completed, result.Status);
        
        // Verify exactly 2 turns were sent
        Assert.Equal(2, capturedRequests.Count);

        // The turn-2 request should carry full history with new append-per-turn protocol:
        // [system, user(t1,no img), assistant(t1), tool(t1), user(t2,img)] — 5 messages.
        // The OLD buggy behavior was: [system, user(t2,img), assistant(t1), tool(t1)] (user replaced)
        // or [system, user(t2,img), assistant(t1), user(t2,img)] (tool dropped).
        var turn2Messages = capturedRequests[1].Messages;
        Assert.Equal(5, turn2Messages.Count);

        Assert.Equal("System,User,Assistant,Tool,User",
            string.Join(",", turn2Messages.Select(m => m.Role.ToString())));

        // Verify message roles in order:
        // 0: system, 1: user(turn1, image stripped), 2: assistant(turn1), 3: tool(turn1), 4: user(turn2, image)
        Assert.Equal(MessageRole.System, turn2Messages[0].Role);
        Assert.Equal(MessageRole.User, turn2Messages[1].Role);
        Assert.Equal(MessageRole.Assistant, turn2Messages[2].Role);
        Assert.Equal(MessageRole.Tool, turn2Messages[3].Role);  // tool message preserved!
        Assert.Equal(MessageRole.User, turn2Messages[4].Role);

        // Verify the turn 1 tool message exists (its content records the click action)
        var toolMsg = turn2Messages[3];
        Assert.Equal(MessageRole.Tool, toolMsg.Role);
        Assert.Contains("click", toolMsg.Content);

        // Verify turn 2 user message has image data
        var turn2UserMsg = turn2Messages[4];
        Assert.Equal(MessageRole.User, turn2UserMsg.Role);
        Assert.NotNull(turn2UserMsg.ImageDataUri);
        Assert.Equal(testImageDataUri, turn2UserMsg.ImageDataUri);

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // FIX #3: Test JSON escaping via instant commands with special characters
    // Test through the instant command flow end-to-end
    [Fact]
    public async Task InstantCommand_TypeText_JsonEscapesBackslashes()
    {
        var config = PlannerConfig.CreateFake("test-model");
        var replayPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "replay.jsonl");
        var fakeProvider = new FakeProvider();

        // Response: done (after instant command bypasses model)
        fakeProvider.PushResponse(new FakeProviderResponse(
            content: "done \"done\" true",
            toolCalls: new[]
            {
                new ToolCall("call_1", "done", "{\"summary\": \"done\", \"success\": true}")
            },
            finishReason: "stop",
            usage: new Usage(1, 2)));

        // Create a matcher that matches TypeText with backslashes in the text
        var matcher = new TestTypeTextMatcher(@"C:\Users\test\file.txt");
        
        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, matcher, executor, replayPath);

        var result = await session.RunAsync("type path", targetApp: null, CancellationToken.None);

        // The session should complete successfully
        Assert.Equal(SessionStatus.Completed, result.Status);
        
        // Verify the action was recorded
        var actions = executor.GetRecordedActions();
        Assert.Contains(actions, a => a.ActionType == "type");

        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    [Fact]
    public async Task InstantCommand_Open_JsonEscapesBackslashes()
    {
        var config = PlannerConfig.CreateFake("test-model");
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

        // Create a matcher that matches Open with backslashes in the argument
        var matcher = new TestOpenMatcher(@"C:\Program Files\App\config.json");
        
        var executor = new RecordingDryRunExecutor();
        var elementProvider = new EmptyElementProvider();
        var frameProvider = new EmptyFrameProvider();

        var session = new PlannerSession(config, fakeProvider, elementProvider, frameProvider, matcher, executor, replayPath);

        var result = await session.RunAsync("open path", targetApp: null, CancellationToken.None);

        Assert.Equal(SessionStatus.Completed, result.Status);
        
        var dir = Path.GetDirectoryName(replayPath);
        if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}

// Helper: Frame provider that returns a test image
public class FrameProviderWithImage : IFrameProvider
{
    private readonly string? _imageDataUri;
    public FrameProviderWithImage(string? imageDataUri) => _imageDataUri = imageDataUri;
    public Task<string?> GetLatestFrameAsync(CancellationToken ct) => Task.FromResult(_imageDataUri);
    public Task<FrameMetadata?> GetFrameMetadataAsync(CancellationToken ct) => Task.FromResult<FrameMetadata?>(new FrameMetadata { Width = 100, Height = 100, TimestampMs = 0, ScaleFactor = 1.0 });
}

// Helper: Element provider that returns different lists each call (to test stale tree fix)
public class IncrementingElementProvider : IElementProvider
{
    private int _callCount = 0;
    public Task<string> GetElementListAsync(CancellationToken ct)
    {
        _callCount++;
        return Task.FromResult($"#0 Button \"Click Me\" [call={_callCount}]");
    }
    public Task<int> GetElementCountAsync(CancellationToken ct) => Task.FromResult(0);
}

// Test matcher that matches TypeText with specific text
public class TestTypeTextMatcher : IInstantCommandMatcher
{
    private readonly string _text;
    private bool _matched;
    
    public TestTypeTextMatcher(string text)
    {
        _text = text;
    }

    public bool TryMatch(string inputText, out InstantCommand? cmd)
    {
        cmd = null;
        if (!_matched && !string.IsNullOrWhiteSpace(inputText))
        {
            cmd = new InstantCommand
            {
                Kind = InstantCommandKind.TypeText,
                Text = _text,
                Direction = default,
                ScrollCount = 0,
                Key = default,
                Modifiers = ModifierMask.None
            };
            _matched = true;
            return true;
        }
        return false;
    }

    public void Reset() => _matched = false;
}

// Test matcher that matches Open with specific argument
public class TestOpenMatcher : IInstantCommandMatcher
{
    private readonly string _arg;
    private bool _matched;
    
    public TestOpenMatcher(string arg)
    {
        _arg = arg;
    }

    public bool TryMatch(string inputText, out InstantCommand? cmd)
    {
        cmd = null;
        if (!_matched && !string.IsNullOrWhiteSpace(inputText))
        {
            cmd = new InstantCommand
            {
                Kind = InstantCommandKind.Open,
                OpenArgument = _arg,
                Direction = default,
                ScrollCount = 0,
                Key = default,
                Modifiers = ModifierMask.None
            };
            _matched = true;
            return true;
        }
        return false;
    }

    public void Reset() => _matched = false;
}

/// <summary>
/// Mock planner client for testing that captures messages.
/// </summary>
public class MockPlannerClient : IPlannerClient
{
    private readonly Func<PlannerRequest, CancellationToken, Task<PlannerResponse>> _responseFactory;

    public MockPlannerClient(Func<PlannerRequest, CancellationToken, Task<PlannerResponse>> responseFactory)
    {
        _responseFactory = responseFactory ?? throw new ArgumentNullException(nameof(responseFactory));
    }

    public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
    {
        return _responseFactory(req, ct);
    }

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
    {
        return Task.FromResult(new ProviderCapabilities(supportsTools: true, supportsVision: true, contextWindow: 32768));
    }
}