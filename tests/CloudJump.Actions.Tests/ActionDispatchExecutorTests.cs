using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Actions;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;
using FluentAssertions;
using Moq;
using Xunit;

namespace CloudJump.Actions.Tests;

/// <summary>
/// Tests for ActionDispatchExecutor - the V1.1 composite executor that handles
/// scroll and open actions locally while delegating other actions to the frozen InputPlanExecutor.
/// </summary>
public class ActionDispatchExecutorTests
{
    private readonly Mock<IUIAutomationAdapter> _mockAdapter;
    private readonly Mock<IDryRunExecutor> _mockInnerExecutor;
    private readonly IntPtr _rootWindow;

    public ActionDispatchExecutorTests()
    {
        _mockAdapter = new Mock<IUIAutomationAdapter>();
        _mockInnerExecutor = new Mock<IDryRunExecutor>();
        _rootWindow = new IntPtr(0x123456);
    }

    private static JsonObject Args(params (string key, object value)[] pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs)
        {
            obj[key] = value switch
            {
                string s => JsonValue.Create(s),
                int i => JsonValue.Create(i),
                bool b => JsonValue.Create(b),
                _ => throw new ArgumentException($"Unsupported value type: {value.GetType()}")
            };
        }
        return obj;
    }

    private static bool KeysMatch(JsonObject jo, string expected)
    {
        return jo.TryGetPropertyValue("keys", out var node) && node?.ToString() == expected;
    }

    private static void AssertActionEquals(DryRunAction actual, string expectedType, JsonObject? expectedParams = null, string? expectedElementRef = null, string? expectedCallId = null)
    {
        actual.Should().NotBeNull();
        actual.ActionType.Should().Be(expectedType);
        if (expectedParams != null)
        {
            actual.Parameters.ToJsonString().Should().Be(expectedParams.ToJsonString());
        }
        if (expectedElementRef != null)
        {
            actual.ElementRef.Should().Be(expectedElementRef);
        }
        if (expectedCallId != null)
        {
            actual.CallId.Should().Be(expectedCallId);
        }
    }

    // A delay that completes almost immediately (simulates the countdown expiring).
    private static Task FastDelay(int ms, CancellationToken ct) => Task.Delay(1, ct);

    // A delay that never completes on its own (only via cancellation) so the test
    // can resolve the confirmation manually.
    private static Task InfiniteDelay(int ms, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);

    private sealed class StubAdvisor : IRiskAdvisor
    {
        private readonly Func<ActionIntent, RiskAssessment?> _fn;
        public StubAdvisor(Func<ActionIntent, RiskAssessment?> fn) => _fn = fn;
        public Task<RiskAssessment?> AdviseAsync(ActionIntent intent, CancellationToken ct = default)
            => Task.FromResult(_fn(intent));
    }

    private (ActionDispatchExecutor executor, StubAdvisor advisor) CreateExecutor(
        SessionMode mode = SessionMode.Background,
        RiskAssessment? forcedAssessment = null,
        ConfirmationGate? gate = null)
    {
        var actualGate = gate ?? new ConfirmationGate(new SafetyConfig(), FastDelay);
        var advisor = new StubAdvisor(_ => forcedAssessment ?? new RiskAssessment
        {
            Category = RiskCategory.None,
            NeedsConfirmation = false
        });

        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: mode,
            confirmationGate: actualGate,
            riskAdvisor: advisor);

        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        return (executor, advisor);
    }

    // ===== Scroll dispatch =====

    [Fact]
    public async Task Scroll_Down_DelegatesToInnerExecutorPressPageDown()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 3), ("element", "#1"));

        // Setup: inner executor should receive "press" calls with "pagedown"
        var callCount = 0;
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                "press",
                It.Is<JsonObject>(jo => KeysMatch(jo, "pagedown")),
                "#1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int t, string c, string tool, JsonObject a, string? e, CancellationToken ct) =>
            {
                callCount++;
                return new DryRunAction
                {
                    TurnNumber = t,
                    ActionType = tool,
                    Parameters = a,
                    ElementRef = e,
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    CallId = c
                };
            });

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        AssertActionEquals(result, "scroll", args, "#1", "call-1");
        callCount.Should().Be(3); // amount = 3
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(
            It.IsAny<int>(),
            It.Is<string>(s => s.Contains("scroll-")),
            "press",
            It.Is<JsonObject>(jo => KeysMatch(jo, "pagedown")),
            "#1",
            It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task Scroll_Up_DelegatesToInnerExecutorPressPageUp()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "up"), ("amount", 2));

        var callCount = 0;
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                "press",
                It.Is<JsonObject>(jo => KeysMatch(jo, "pageup")),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int t, string c, string tool, JsonObject a, string? e, CancellationToken ct) =>
            {
                callCount++;
                return new DryRunAction
                {
                    TurnNumber = t,
                    ActionType = tool,
                    Parameters = a,
                    ElementRef = e,
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    CallId = c
                };
            });

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None);

        AssertActionEquals(result, "scroll", args);
        callCount.Should().Be(2); // amount = 2
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(
            It.IsAny<int>(),
            It.Is<string>(s => s.Contains("scroll-")),
            "press",
            It.Is<JsonObject>(jo => KeysMatch(jo, "pageup")),
            null,
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Scroll_DefaultAmount_UsesThree()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down")); // no amount

        var callCount = 0;
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                "press",
                It.Is<JsonObject>(jo => KeysMatch(jo, "pagedown")),
                "#0",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int t, string c, string tool, JsonObject a, string? e, CancellationToken ct) =>
            {
                callCount++;
                return new DryRunAction
                {
                    TurnNumber = t,
                    ActionType = tool,
                    Parameters = a,
                    ElementRef = e,
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    CallId = c
                };
            });

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, "#0", CancellationToken.None);

        AssertActionEquals(result, "scroll", args, "#0");
        callCount.Should().Be(3); // default amount = 3
    }

    [Fact]
    public async Task Scroll_InvalidDirection_ThrowsPlanExecutionException()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "sideways"));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll direction must be 'up' or 'down' (got 'sideways')*");
    }

    [Fact]
    public async Task Scroll_ZeroAmount_ThrowsPlanExecutionException()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 0));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll amount must be > 0*");
    }

    [Fact]
    public async Task Scroll_DryRunMode_RecordsWithoutExecuting()
    {
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("direction", "down"), ("amount", 3));

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        AssertActionEquals(result, "scroll", args, "#1");
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scroll_GuideModeWithConfirmation_ConfirmsBeforeExecuting()
    {
        // Setup: attach event handler BEFORE calling ExecuteAsync to catch the request
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = true });
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Guide,
            confirmationGate: gate,
            riskAdvisor: advisor);
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        var callCount = 0;
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                "press",
                It.Is<JsonObject>(jo => KeysMatch(jo, "pagedown")),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int t, string c, string tool, JsonObject a, string? e, CancellationToken ct) =>
            {
                callCount++;
                return new DryRunAction
                {
                    TurnNumber = t,
                    ActionType = tool,
                    Parameters = a,
                    ElementRef = e,
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    CallId = c
                };
            });

        var args = Args(("direction", "down"), ("amount", 1));

        // Set up TCS to capture the confirmation request
        var requestCapture = new TaskCompletionSource<ConfirmationRequest>();
        ConfirmationRequest? capturedRequest = null;
        gate.Requested += r => { capturedRequest = r; requestCapture.TrySetResult(r); };

        // Now start execution - it will call ConfirmIfNeededAsync, which calls RequestAsync,
        // which fires the Requested event. The event handler will capture the request.
        var execTask = executor.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None);

        // Wait for the request to be captured (with timeout to fail fast if event never fires)
        await requestCapture.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Resolve confirmation to allow
        capturedRequest.Should().NotBeNull();
        gate.Resolve(capturedRequest!.ConfirmId, ConfirmationOutcome.Allowed);

        var result = await execTask;

        AssertActionEquals(result, "scroll", args);
        callCount.Should().Be(1);
    }

    [Fact]
    public async Task Scroll_GuideModeVetoed_ThrowsPlanExecutionException()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = true });
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Guide,
            confirmationGate: gate,
            riskAdvisor: advisor);
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        var args = Args(("direction", "down"), ("amount", 1));

        var requestCapture = new TaskCompletionSource<ConfirmationRequest>();
        ConfirmationRequest? capturedRequest = null;
        gate.Requested += r => { capturedRequest = r; requestCapture.TrySetResult(r); };

        var execTask = executor.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None);

        await requestCapture.Task.WaitAsync(TimeSpan.FromSeconds(2));

        capturedRequest.Should().NotBeNull();
        gate.Resolve(capturedRequest!.ConfirmId, ConfirmationOutcome.Denied);

        await execTask.Invoking(t => t).Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll vetoed by user (guide mode)*");
    }

    // ===== Gate blocking tests =====

    [Fact]
    public async Task Scroll_StoppedSession_ThrowsPlanExecutionException()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), FastDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = false });
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Background,
            confirmationGate: gate,
            riskAdvisor: advisor);
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        // Stop the session
        safety.Stop(StopReason.KillSwitch);
        safety.IsStopped.Should().BeTrue();

        var args = Args(("direction", "down"), ("amount", 1));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*safety gate vetoed scroll: session stopped*");

        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Open_StoppedSession_ThrowsPlanExecutionException()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), FastDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = false });
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Background,
            confirmationGate: gate,
            riskAdvisor: advisor);
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        // Stop the session
        safety.Stop(StopReason.UserCancel);
        safety.IsStopped.Should().BeTrue();

        var args = Args(("target", "https://example.com"));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*safety gate vetoed open: session stopped*");
    }

    [Fact]
    public async Task Scroll_DryRunMode_VetoedByGate_RecordsWithoutExecuting()
    {
        // In DryRun mode, the synchronous gate also vetoes (mode check)
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("direction", "down"), ("amount", 1));

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        AssertActionEquals(result, "scroll", args, "#1");
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ===== Open dispatch =====
    // Note: These tests verify parameter parsing and recording behavior.
    // Open in Background mode actually calls Process.Start which has side effects.
    // DryRun mode tests verify the dispatch logic without launching anything.

    [Fact]
    public async Task Open_WithUrl_RecordsCorrectly()
    {
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "https://example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_WithMailto_RecordsCorrectly()
    {
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "mailto:test@example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_WithAppName_RecordsCorrectly()
    {
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "notepad"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_MissingTarget_ThrowsPlanExecutionException()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("target", ""));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*open target is required*");
    }

    [Fact]
    public async Task Open_DryRunMode_RecordsWithoutExecuting()
    {
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "https://example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_GuideModeWithConfirmation_ConfirmsBeforeExecuting()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = true });
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Guide,
            confirmationGate: gate,
            riskAdvisor: advisor);
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        var args = Args(("target", "https://example.com"));

        var requestCapture = new TaskCompletionSource<ConfirmationRequest>();
        ConfirmationRequest? capturedRequest = null;
        gate.Requested += r => { capturedRequest = r; requestCapture.TrySetResult(r); };

        var execTask = executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        await requestCapture.Task.WaitAsync(TimeSpan.FromSeconds(2));

        capturedRequest.Should().NotBeNull();
        gate.Resolve(capturedRequest!.ConfirmId, ConfirmationOutcome.Allowed);

        var result = await execTask;

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_GuideModeVetoed_ThrowsPlanExecutionException()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = true });
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Guide,
            confirmationGate: gate,
            riskAdvisor: advisor);
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        var args = Args(("target", "https://example.com"));

        var requestCapture = new TaskCompletionSource<ConfirmationRequest>();
        ConfirmationRequest? capturedRequest = null;
        gate.Requested += r => { capturedRequest = r; requestCapture.TrySetResult(r); };

        var execTask = executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        await requestCapture.Task.WaitAsync(TimeSpan.FromSeconds(2));

        capturedRequest.Should().NotBeNull();
        gate.Resolve(capturedRequest!.ConfirmId, ConfirmationOutcome.Denied);

        await execTask.Invoking(t => t).Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*open vetoed by user (guide mode)*");
    }

    // ===== Delegation to the frozen executor =====

    [Fact]
    public async Task Click_DelegatesToInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var expectedArgs = Args(("element", "#1"));
        var expectedAction = new DryRunAction
        {
            TurnNumber = 1,
            ActionType = "click",
            Parameters = expectedArgs,
            ElementRef = "#1",
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = "call-1"
        };
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(1, "call-1", "click", expectedArgs, "#1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedAction);

        var result = await executor.ExecuteAsync(1, "call-1", "click", expectedArgs, "#1", CancellationToken.None);

        AssertActionEquals(result, "click", expectedArgs, "#1", "call-1");
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(1, "call-1", "click", expectedArgs, "#1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Type_DelegatesToInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var expectedArgs = Args(("text", "hello"));
        var expectedAction = new DryRunAction
        {
            TurnNumber = 1,
            ActionType = "type",
            Parameters = expectedArgs,
            ElementRef = "#2",
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = "call-2"
        };
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(1, "call-2", "type", expectedArgs, "#2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedAction);

        var result = await executor.ExecuteAsync(1, "call-2", "type", expectedArgs, "#2", CancellationToken.None);

        AssertActionEquals(result, "type", expectedArgs, "#2", "call-2");
    }

    [Fact]
    public async Task Press_DelegatesToInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var expectedArgs = Args(("key", "Enter"));
        var expectedAction = new DryRunAction
        {
            TurnNumber = 1,
            ActionType = "press",
            Parameters = expectedArgs,
            ElementRef = null,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = "call-3"
        };
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(1, "call-3", "press", expectedArgs, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedAction);

        var result = await executor.ExecuteAsync(1, "call-3", "press", expectedArgs, null, CancellationToken.None);

        AssertActionEquals(result, "press", expectedArgs, null, "call-3");
    }

    [Fact]
    public async Task Wait_DelegatesToInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var expectedArgs = Args(("ms", 500));
        var expectedAction = new DryRunAction
        {
            TurnNumber = 1,
            ActionType = "wait",
            Parameters = expectedArgs,
            ElementRef = null,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = "call-4"
        };
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(1, "call-4", "wait", expectedArgs, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedAction);

        var result = await executor.ExecuteAsync(1, "call-4", "wait", expectedArgs, null, CancellationToken.None);

        AssertActionEquals(result, "wait", expectedArgs, null, "call-4");
    }

    [Fact]
    public async Task Inspect_DelegatesToInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var expectedArgs = Args(("query", "button"));
        var expectedAction = new DryRunAction
        {
            TurnNumber = 1,
            ActionType = "inspect",
            Parameters = expectedArgs,
            ElementRef = null,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = "call-5"
        };
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(1, "call-5", "inspect", expectedArgs, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedAction);

        var result = await executor.ExecuteAsync(1, "call-5", "inspect", expectedArgs, null, CancellationToken.None);

        AssertActionEquals(result, "inspect", expectedArgs, null, "call-5");
    }

    [Fact]
    public async Task Done_DelegatesToInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var expectedArgs = new JsonObject();
        var expectedAction = new DryRunAction
        {
            TurnNumber = 1,
            ActionType = "done",
            Parameters = expectedArgs,
            ElementRef = null,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = "call-6"
        };
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(1, "call-6", "done", expectedArgs, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedAction);

        var result = await executor.ExecuteAsync(1, "call-6", "done", expectedArgs, null, CancellationToken.None);

        AssertActionEquals(result, "done", expectedArgs, null, "call-6");
    }

    // ===== Frozen executor isolation =====

    [Fact]
    public async Task Scroll_DoesNotCallInnerExecutorForScrollTool()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 1));

        // Scroll should call inner executor for "press" but NOT for "scroll"
        await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), "scroll", It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Open_DoesNotCallInnerExecutor()
    {
        var (executor, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "https://example.com"));

        await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), "open", It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ===== Recording =====

    [Fact]
    public async Task GetRecordedActions_ReturnsActions()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);

        _mockInnerExecutor.Setup(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int t, string c, string tool, JsonObject a, string? e, CancellationToken ct) => new DryRunAction
            {
                TurnNumber = t,
                ActionType = tool,
                Parameters = a,
                ElementRef = e,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CallId = c
            });

        await executor.ExecuteAsync(1, "call-1", "scroll", Args(("direction", "down")), null, CancellationToken.None);
        await executor.ExecuteAsync(1, "call-2", "click", Args(("element", "#1")), "#1", CancellationToken.None);
        await executor.ExecuteAsync(1, "call-3", "open", Args(("target", "https://example.com")), null, CancellationToken.None);

        var actions = executor.GetRecordedActions();

        actions.Should().HaveCount(3);
        actions[0].ActionType.Should().Be("scroll");
        actions[1].ActionType.Should().Be("click");
        actions[2].ActionType.Should().Be("open");
    }

    [Fact]
    public async Task Clear_ClearsRecordedActions()
    {
        var (executor, _) = CreateExecutor(SessionMode.Background);

        await executor.ExecuteAsync(1, "call-1", "scroll", Args(("direction", "down")), null, CancellationToken.None);
        executor.GetRecordedActions().Should().HaveCount(1);

        executor.Clear();

        executor.GetRecordedActions().Should().BeEmpty();
    }
}