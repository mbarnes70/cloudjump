using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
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

    private sealed class RecordingLauncher
    {
        public ProcessStartInfo? LastStartInfo { get; private set; }
        public int CallCount { get; private set; }

        public Process? Launch(ProcessStartInfo psi)
        {
            LastStartInfo = psi;
            CallCount++;
            return null; // Never actually launch
        }
    }

    private (ActionDispatchExecutor executor, StubAdvisor advisor, RecordingLauncher launcher) CreateExecutor(
        SessionMode mode = SessionMode.Background,
        RiskAssessment? forcedAssessment = null,
        ConfirmationGate? gate = null,
        RecordingLauncher? launcher = null)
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

        var actualLauncher = launcher ?? new RecordingLauncher();
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow,
            actualLauncher.Launch);

        return (executor, advisor, actualLauncher);
    }

    /// <summary>
    /// Tier 2 helper: executor built with a custom <see cref="SafetyConfig"/>
    /// (audit sink, allowlist, opt-in toggles) and optional session id provider.
    /// </summary>
    private (ActionDispatchExecutor executor, RecordingLauncher launcher, ConfirmationGate gate, SafetyService safety) CreateTier2Executor(
        SafetyConfig config,
        SessionMode mode,
        ConfirmationGate? gate = null,
        RecordingLauncher? launcher = null,
        Func<string?>? sessionIdProvider = null)
    {
        var actualGate = gate ?? new ConfirmationGate(config, FastDelay);
        var advisor = new StubAdvisor(_ => new RiskAssessment
        {
            Category = RiskCategory.None,
            NeedsConfirmation = false
        });

        var safety = new SafetyService(
            config: config,
            initialMode: mode,
            confirmationGate: actualGate,
            riskAdvisor: advisor);

        var actualLauncher = launcher ?? new RecordingLauncher();
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow,
            actualLauncher.Launch,
            sessionIdProvider);

        return (executor, actualLauncher, actualGate, safety);
    }

    // ===== Scroll dispatch =====

    [Fact]
    public async Task Scroll_Down_DelegatesToInnerExecutorPressPageDown()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "sideways"));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll direction must be 'up' or 'down' (got 'sideways')*");
    }

    [Fact]
    public async Task Scroll_ZeroAmount_ThrowsPlanExecutionException()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 0));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll amount must be between 1 and 20*");
    }

    [Fact]
    public async Task Scroll_AmountTwentyOne_ThrowsPlanExecutionException()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 21));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll amount must be between 1 and 20*");
    }

    [Fact]
    public async Task Scroll_AmountTwenty_Succeeds()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 20));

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

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None);

        AssertActionEquals(result, "scroll", args);
        callCount.Should().Be(20);
    }

    [Fact]
    public async Task Scroll_DryRunMode_RecordsWithoutExecuting()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("direction", "down"), ("amount", 3));

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        AssertActionEquals(result, "scroll", args, "#1");
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scroll_GuideMode_RejectedBeforeConfirmation_NoGateRequest()
    {
        // Guide mode should reject scroll immediately WITHOUT raising a ConfirmationGate request
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var (executor, _, _) = CreateExecutor(SessionMode.Guide, gate: gate);

        var args = Args(("direction", "down"), ("amount", 1));
        bool gateRequested = false;
        gate.Requested += _ => gateRequested = true;

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll not available in guide mode*");

        gateRequested.Should().BeFalse("Guide mode must not raise a confirmation request");
    }

    [Fact]
    public async Task Scroll_GuideModeVetoed_ThrowsPlanExecutionException()
    {
        // This test now verifies the reject behavior (no confirmation flow exists anymore)
        var (executor, _, _) = CreateExecutor(SessionMode.Guide);
        var args = Args(("direction", "down"), ("amount", 1));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll not available in guide mode*");
    }

    // ===== Gate blocking tests =====

    [Fact]
    public async Task Scroll_StoppedSession_ThrowsPlanExecutionException()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), FastDelay);
        var (executor, _, _) = CreateExecutor(SessionMode.Background, gate: gate);

        // Stop the session
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Background,
            confirmationGate: gate,
            riskAdvisor: new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = false }));
        safety.Stop(StopReason.KillSwitch);
        safety.IsStopped.Should().BeTrue();

        // Need to recreate executor with stopped safety
        var stoppedExecutor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow);

        var args = Args(("direction", "down"), ("amount", 1));

        await stoppedExecutor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*safety gate vetoed scroll: session stopped*");

        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Open_StoppedSession_ThrowsPlanExecutionException()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), FastDelay);
        var safety = new SafetyService(
            config: new SafetyConfig(),
            initialMode: SessionMode.Background,
            confirmationGate: gate,
            riskAdvisor: new StubAdvisor(_ => new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = false }));
        var executor = new ActionDispatchExecutor(
            _mockInnerExecutor.Object,
            safety,
            _mockAdapter.Object,
            () => _rootWindow,
            new RecordingLauncher().Launch);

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
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("direction", "down"), ("amount", 1));

        var result = await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        AssertActionEquals(result, "scroll", args, "#1");
        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ===== Open dispatch =====
    // Note: These tests verify parameter parsing and recording behavior.
    // All tests use a RecordingLauncher stub - NO test launches a real process.

    [Fact]
    public async Task Open_WithUrl_RecordsCorrectly()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "https://example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_WithMailto_RecordsCorrectly()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "mailto:test@example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_WithAppName_RecordsCorrectly()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "notepad"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_MissingTarget_ThrowsPlanExecutionException()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("target", ""));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*open target is required*");
    }

    [Fact]
    public async Task Open_DryRunMode_RecordsWithoutExecuting()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun);
        var args = Args(("target", "https://example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
    }

    [Fact]
    public async Task Open_GuideMode_RejectedBeforeConfirmation_NoGateRequest()
    {
        // Guide mode should reject open immediately WITHOUT raising a ConfirmationGate request
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        var (executor, _, _) = CreateExecutor(SessionMode.Guide, gate: gate);

        var args = Args(("target", "https://example.com"));
        bool gateRequested = false;
        gate.Requested += _ => gateRequested = true;

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*Guide mode is read-only*");

        gateRequested.Should().BeFalse("Guide mode must not raise a confirmation request");
    }

    [Fact]
    public async Task Open_GuideModeVetoed_ThrowsPlanExecutionException()
    {
        // This test now verifies the reject behavior (no confirmation flow exists anymore)
        var (executor, _, _) = CreateExecutor(SessionMode.Guide);
        var args = Args(("target", "https://example.com"));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*Guide mode is read-only*");
    }

    [Fact]
    public async Task Open_BackgroundMode_LauncherSeamReceivesCorrectProcessStartInfo()
    {
        // Background mode should call the launcher seam with correct ProcessStartInfo
        // but NOT actually launch anything (stub returns null)
        var launcher = new RecordingLauncher();
        var (executor, _, _) = CreateExecutor(SessionMode.Background, launcher: launcher);
        var args = Args(("target", "https://example.com"));

        var result = await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        AssertActionEquals(result, "open", args);
        launcher.CallCount.Should().Be(1);
        launcher.LastStartInfo.Should().NotBeNull();
        launcher.LastStartInfo!.FileName.Should().Be("https://example.com");
        launcher.LastStartInfo.UseShellExecute.Should().BeTrue();
        launcher.LastStartInfo.Verb.Should().Be("open");
    }

    // ===== Delegation to the frozen executor =====

    [Fact]
    public async Task Click_DelegatesToInnerExecutor()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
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
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 1));

        // Scroll should call inner executor for "press" but NOT for "scroll"
        await executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), "scroll", It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Open_DoesNotCallInnerExecutor()
    {
        var launcher = new RecordingLauncher();
        var (executor, _, _) = CreateExecutor(SessionMode.DryRun, launcher: launcher);
        var args = Args(("target", "https://example.com"));

        await executor.ExecuteAsync(1, "call-1", "open", args, null, CancellationToken.None);

        _mockInnerExecutor.Verify(e => e.ExecuteAsync(It.IsAny<int>(), It.IsAny<string>(), "open", It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ===== Recording =====

    [Fact]
    public async Task GetRecordedActions_ReturnsActions()
    {
        var launcher = new RecordingLauncher();
        var (executor, _, _) = CreateExecutor(SessionMode.Background, launcher: launcher);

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
        var launcher = new RecordingLauncher();
        var (executor, _, _) = CreateExecutor(SessionMode.Background, launcher: launcher);

        await executor.ExecuteAsync(1, "call-1", "scroll", Args(("direction", "down")), null, CancellationToken.None);
        executor.GetRecordedActions().Should().HaveCount(1);

        executor.Clear();

        executor.GetRecordedActions().Should().BeEmpty();
    }

    // ===== Fix 3: Validation errors are recorded =====

    [Fact]
    public async Task Scroll_NonIntegerAmount_ThrowsRecordedPlanExecutionException()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", "not-a-number")); // string instead of int

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll amount must be an integer*");

        // The action should be recorded even on validation failure
        var actions = executor.GetRecordedActions();
        actions.Should().HaveCount(1);
        actions[0].ActionType.Should().Be("scroll");
    }

    [Fact]
    public async Task Scroll_NegativeAmount_ThrowsRecordedPlanExecutionException()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", -5));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll amount must be between 1 and 20*");

        var actions = executor.GetRecordedActions();
        actions.Should().HaveCount(1);
        actions[0].ActionType.Should().Be("scroll");
    }

    [Fact]
    public async Task Scroll_AmountZero_ThrowsRecordedPlanExecutionException()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 0));

        await executor.Invoking(e => e.ExecuteAsync(1, "call-1", "scroll", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*scroll amount must be between 1 and 20*");

        var actions = executor.GetRecordedActions();
        actions.Should().HaveCount(1);
        actions[0].ActionType.Should().Be("scroll");
    }

    // ===== Fix 4: Recording hygiene - turn number pass-through + double-recording shape =====

    [Fact]
    public async Task Scroll_PassThroughTurnNumber_InnerRecordsWithRealTurnNumber()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);
        var args = Args(("direction", "down"), ("amount", 2), ("element", "#42"));

        var innerCalls = new List<(int TurnNumber, string CallId)>();
        _mockInnerExecutor.Setup(e => e.ExecuteAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                "press",
                It.IsAny<JsonObject>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int t, string c, string tool, JsonObject a, string? e, CancellationToken ct) =>
            {
                innerCalls.Add((t, c));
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

        // Execute with turnNumber = 5
        var result = await executor.ExecuteAsync(5, "call-scroll-1", "scroll", args, "#42", CancellationToken.None);

        // Outer (decorator) records the composite scroll action with turnNumber = 5
        result.TurnNumber.Should().Be(5);
        result.ActionType.Should().Be("scroll");
        result.CallId.Should().Be("call-scroll-1");

        var recorded = executor.GetRecordedActions();
        recorded.Should().HaveCount(1);
        recorded[0].TurnNumber.Should().Be(5);
        recorded[0].ActionType.Should().Be("scroll");

        // Inner executor received the REAL turnNumber (5) for each synthetic press
        innerCalls.Should().HaveCount(2);
        innerCalls[0].TurnNumber.Should().Be(5);
        innerCalls[1].TurnNumber.Should().Be(5);

        // Inner callIds have the -scroll-{i} suffix
        innerCalls[0].CallId.Should().Be("#42-scroll-0");
        innerCalls[1].CallId.Should().Be("#42-scroll-1");
    }

    [Fact]
    public async Task Scroll_DirectionCasing_UP_Down_AcceptedViaToLowerInvariant()
    {
        var (executor, _, _) = CreateExecutor(SessionMode.Background);

        // "UP" (uppercase) should be accepted
        var argsUpper = Args(("direction", "UP"), ("amount", 1));
        var resultUpper = await executor.ExecuteAsync(1, "call-1", "scroll", argsUpper, null, CancellationToken.None);
        resultUpper.ActionType.Should().Be("scroll");

        // "Down" (mixed case) should be accepted
        var argsMixed = Args(("direction", "Down"), ("amount", 1));
        var resultMixed = await executor.ExecuteAsync(2, "call-2", "scroll", argsMixed, null, CancellationToken.None);
        resultMixed.ActionType.Should().Be("scroll");

        // "down" (lowercase) should be accepted
        var argsLower = Args(("direction", "down"), ("amount", 1));
        var resultLower = await executor.ExecuteAsync(3, "call-3", "scroll", argsLower, null, CancellationToken.None);
        resultLower.ActionType.Should().Be("scroll");

        // All three recorded
        var actions = executor.GetRecordedActions();
        actions.Should().HaveCount(3);
    }

    // ===== V1.1 Tier 2 (user-approved D-16): open-target validation (A + B + D + E) =====
    // QA finding F3 — see docs/PROPOSAL-open-target-validation.md.

    // ---- D: input sanitization ------------------------------------------------

    [Fact]
    public async Task Open_Tier2_ControlCharTarget_RejectedBeforeProcessing()
    {
        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "\u0001https://example.com")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*disallowed characters*");

        launcher.CallCount.Should().Be(0, "a malformed target must never reach the launcher");
    }

    [Fact]
    public async Task Open_Tier2_EmbeddedQuoteTarget_Rejected()
    {
        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", @"C:\Users\me\report ""final"".pdf")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*disallowed characters*");

        launcher.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Open_Tier2_BacktickTarget_Rejected()
    {
        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "`C:\\x\\y`")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*disallowed characters*");

        launcher.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Open_Tier2_ShellMetacharTarget_Rejected()
    {
        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "https://example.com&calc")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*disallowed characters*");

        launcher.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Open_Tier2_ParenthesesInPath_NotRejected()
    {
        // Legitimate Windows paths contain parentheses — they must stay frictionless.
        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background);

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "C:\\Program Files (x86)\\Common Files")), null, CancellationToken.None);

        launcher.CallCount.Should().Be(1);
        launcher.LastStartInfo!.FileName.Should().Be("C:\\Program Files (x86)\\Common Files");
    }

    [Fact]
    public async Task Open_Tier2_AngleBracketInQuery_NotRejected()
    {
        // Angle brackets appear in URL query strings and are NOT shell-dangerous here.
        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background);

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "https://example.com/search?q=a<b")), null, CancellationToken.None);

        launcher.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Open_Tier2_RejectMalformedFlagOff_LegacyPassThrough()
    {
        var config = new SafetyConfig { RejectMalformedOpenTargets = false };
        var (executor, launcher, _, _) = CreateTier2Executor(config, SessionMode.Background);

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "C:\\odd;name.txt")), null, CancellationToken.None);

        launcher.CallCount.Should().Be(1, "with the sanitize toggle off, the target passes through as before");
    }

    // ---- A: scheme allowlist ---------------------------------------------------

    [Fact]
    public void Open_Tier2_Classify_AllowedSchemesAreNotDangerous()
    {
        var config = new SafetyConfig();
        RiskClassifier.IsDangerousOpenTarget("https://example.com/page", config).Should().BeFalse();
        RiskClassifier.IsDangerousOpenTarget("http://example.com", config).Should().BeFalse();
        RiskClassifier.IsDangerousOpenTarget("file:///C:/Users/me/doc.pdf", config).Should().BeFalse();
        RiskClassifier.IsDangerousOpenTarget("ms-settings:", config).Should().BeFalse();
    }

    [Fact]
    public void Open_Tier2_Classify_NonAllowlistedSchemesAreDangerous()
    {
        var config = new SafetyConfig();
        RiskClassifier.IsDangerousOpenTarget("teams://join?code=x", config).Should().BeTrue();
        RiskClassifier.IsDangerousOpenTarget("javascript:alert(1)", config).Should().BeTrue();
        RiskClassifier.IsDangerousOpenTarget("ftp://files.example.com", config).Should().BeTrue();
    }

    [Fact]
    public void Open_Tier2_Classify_SchemeAllowlistIsExtendable()
    {
        var config = new SafetyConfig();
        config.AllowedOpenSchemes.Add("teams");
        RiskClassifier.IsDangerousOpenTarget("teams://join?code=x", config).Should().BeFalse();
    }

    // ---- B: dangerous-target detection ----------------------------------------

    [Fact]
    public void Open_Tier2_Classify_MailtoExeUncAndExtensionsAreDangerous()
    {
        var config = new SafetyConfig();
        RiskClassifier.IsDangerousOpenTarget("mailto:attacker@evil.com", config).Should().BeTrue();
        RiskClassifier.IsDangerousOpenTarget("C:\\Temp\\malware.exe", config).Should().BeTrue();
        RiskClassifier.IsDangerousOpenTarget(@"\\attacker-server\share\file.txt", config).Should().BeTrue();
        foreach (string ext in new[] { ".bat", ".cmd", ".ps1", ".msi", ".lnk" })
            RiskClassifier.IsDangerousOpenTarget("C:\\x\\y" + ext, config).Should().BeTrue($"because of {ext}");
    }

    [Fact]
    public void Open_Tier2_Classify_SafeTargetsAreNotDangerous()
    {
        var config = new SafetyConfig();
        RiskClassifier.IsDangerousOpenTarget("notepad", config).Should().BeFalse();
        RiskClassifier.IsDangerousOpenTarget("calc", config).Should().BeFalse();
        RiskClassifier.IsDangerousOpenTarget("C:\\Users\\me\\Documents", config).Should().BeFalse();
        RiskClassifier.IsDangerousOpenTarget("C:\\Users\\me\\Documents\\report.pdf", config).Should().BeFalse();
    }

    [Fact]
    public void Open_Tier2_Classify_OpenIntentCarriesOpenDangerousCategory()
    {
        var config = new SafetyConfig();
        var assessment = RiskClassifier.Classify(new ActionIntent("open", Target: "C:\\Temp\\malware.exe"), config);
        assessment.Category.Should().Be(RiskCategory.OpenDangerous);
        assessment.NeedsConfirmation.Should().BeTrue();
    }

    [Fact]
    public async Task Open_Tier2_ConfirmToggleOff_SkipsDangerousConfirmation()
    {
        var gate = new ConfirmationGate(new SafetyConfig { ConfirmBeforeOpenDangerous = false }, InfiniteDelay);
        bool gateRequested = false;
        gate.Requested += _ => gateRequested = true;

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig { ConfirmBeforeOpenDangerous = false }, SessionMode.Background, gate: gate);

        // "script.ps1" is dangerous only by extension — no keyword-set collision.
        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "C:\\temp\\script.ps1")), null, CancellationToken.None);

        gateRequested.Should().BeFalse();
        launcher.CallCount.Should().Be(1, "confirmation disabled → the open proceeds without a pill");
    }

    // ---- B: forced confirmation in all modes ----------------------------------

    [Fact]
    public async Task Open_Tier2_Dangerous_Background_ConfirmedThenLaunched()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        ConfirmationRequest? seen = null;
        gate.Requested += req => { seen = req; gate.Resolve(req.ConfirmId, ConfirmationOutcome.Allowed); };

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background, gate: gate);

        var result = await executor.ExecuteAsync(1, "c1", "open", Args(("target", "mailto:boss@corp.example")), null, CancellationToken.None);
        result.ActionType.Should().Be("open");

        launcher.CallCount.Should().Be(1, "a confirmed dangerous open still launches");
        launcher.LastStartInfo!.FileName.Should().Be("mailto:boss@corp.example");
        seen.Should().NotBeNull("a confirmation pill must be raised");
        seen!.Category.Should().Be(RiskCategory.OpenDangerous);
        seen.Prompt.Should().Contain("mailto:boss@corp.example");
    }

    [Fact]
    public async Task Open_Tier2_Dangerous_Background_Denied_Vetoes()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        gate.Requested += req => gate.Resolve(req.ConfirmId, ConfirmationOutcome.Denied);

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background, gate: gate);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "C:\\Temp\\malware.exe")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*user declined*");

        launcher.CallCount.Should().Be(0, "a denied confirmation must not launch");
    }

    [Fact]
    public async Task Open_Tier2_Dangerous_Drive_OptIn_ConfirmedThenLaunched()
    {
        // Kill switch OFF: this test isolates the confirm-then-launch flow; kill-switch
        // arming is Safety's contract (Safety.Tests). The CR-V2 gate veto refuses Drive
        // actions when the kill switch is enabled but no monitor is armed.
        var gate = new ConfirmationGate(new SafetyConfig { DriveOptIn = true, KillSwitchEnabled = false }, InfiniteDelay);
        gate.Requested += req => gate.Resolve(req.ConfirmId, ConfirmationOutcome.Allowed);

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig { DriveOptIn = true, KillSwitchEnabled = false }, SessionMode.Drive, gate: gate);

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", @"\\evil\share\file.txt")), null, CancellationToken.None);

        launcher.CallCount.Should().Be(1);
        launcher.LastStartInfo!.FileName.Should().Be(@"\\evil\share\file.txt");
    }

    [Fact]
    public async Task Open_Tier2_Drive_NoOptIn_SyncGateVetoesBeforeConfirmation()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        bool gateRequested = false;
        gate.Requested += _ => gateRequested = true;

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Drive, gate: gate);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "https://example.com")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*drive mode requires explicit opt-in*");

        gateRequested.Should().BeFalse("the sync gate vetoes before any confirmation is raised");
        launcher.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Open_Tier2_SafeTarget_NoConfirmationRaised()
    {
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        bool gateRequested = false;
        gate.Requested += _ => gateRequested = true;

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background, gate: gate);

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "notepad")), null, CancellationToken.None);

        gateRequested.Should().BeFalse("the common http(s)/folder/app path must stay frictionless");
        launcher.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Open_Tier2_Dangerous_CountdownAutoDenies()
    {
        // Default gate uses FastDelay: the (1 ms) countdown expires and the
        // configured posture applies — CountdownAutoProceeds=false → deny.
        var config = new SafetyConfig { CountdownAutoProceeds = false };
        var (executor, launcher, _, _) = CreateTier2Executor(config, SessionMode.Background);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "mailto:x@evil.com")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*user declined*");

        launcher.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Open_Tier2_Dangerous_Guide_RejectedWithOptionACopy()
    {
        // Even a dangerous target is rejected by the Guide fail-closed invariant
        // BEFORE any confirmation is raised (D-16 Option A).
        var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
        bool gateRequested = false;
        gate.Requested += _ => gateRequested = true;

        var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Guide, gate: gate);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "mailto:x@corp.example")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*Guide mode is read-only*");

        gateRequested.Should().BeFalse();
        launcher.CallCount.Should().Be(0);
    }

    // ---- E: audit records ------------------------------------------------------

    [Fact]
    public async Task Open_Tier2_AuditRecord_FullFields()
    {
        var records = new List<OpenAuditRecord>();
        var config = new SafetyConfig { OpenAuditSink = records.Add };
        var (executor, launcher, _, _) = CreateTier2Executor(config, SessionMode.Background, sessionIdProvider: () => "sess-42");

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "notepad")), null, CancellationToken.None);

        records.Should().HaveCount(1);
        records[0].Target.Should().Be("notepad");
        records[0].Category.Should().Be(RiskCategory.None);
        records[0].NeedsConfirmation.Should().BeFalse();
        records[0].Mode.Should().Be(SessionMode.Background);
        records[0].Allowed.Should().BeTrue();
        records[0].SessionId.Should().Be("sess-42");
        records[0].Timestamp.Should().BeOnOrAfter(DateTimeOffset.UtcNow.AddMinutes(-5));
        launcher.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Open_Tier2_AuditRecord_DangerousDenial()
    {
        var records = new List<OpenAuditRecord>();
        // Kill switch OFF: this test isolates the confirmation-denial audit path; with
        // the kill switch armed-but-unarmed the CR-V2 gate veto would deny the open
        // before confirmation ever fires (passing for the wrong reason).
        var config = new SafetyConfig { DriveOptIn = true, KillSwitchEnabled = false, OpenAuditSink = records.Add };
        var gate = new ConfirmationGate(config, InfiniteDelay);
        gate.Requested += req => gate.Resolve(req.ConfirmId, ConfirmationOutcome.Denied);

        var (executor, launcher, _, _) = CreateTier2Executor(config, SessionMode.Drive, gate: gate);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "C:\\temp\\script.ps1")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>();

        launcher.CallCount.Should().Be(0);
        records.Should().HaveCount(1);
        records[0].Target.Should().Be("C:\\temp\\script.ps1");
        records[0].Category.Should().Be(RiskCategory.OpenDangerous);
        records[0].NeedsConfirmation.Should().BeTrue();
        records[0].Allowed.Should().BeFalse();
        records[0].Mode.Should().Be(SessionMode.Drive);
    }

    [Fact]
    public async Task Open_Tier2_MalformedTarget_AuditAllowedFalse()
    {
        var records = new List<OpenAuditRecord>();
        var config = new SafetyConfig { OpenAuditSink = records.Add };
        var (executor, launcher, _, _) = CreateTier2Executor(config, SessionMode.Background);

        await executor.Invoking(e => e.ExecuteAsync(1, "c1", "open", Args(("target", "\u0001https://example.com")), null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>();

        launcher.CallCount.Should().Be(0);
        records.Should().HaveCount(1);
        records[0].Target.Should().Be("\u0001https://example.com");
        records[0].Category.Should().Be(RiskCategory.None);
        records[0].NeedsConfirmation.Should().BeFalse();
        records[0].Allowed.Should().BeFalse();
        records[0].Mode.Should().Be(SessionMode.Background);
    }

    [Fact]
    public async Task Open_Tier2_AuditSinkThrowing_DoesNotBlockLaunch()
    {
        var config = new SafetyConfig
        {
            OpenAuditSink = _ => throw new InvalidOperationException("sink down")
        };
        var (executor, launcher, _, _) = CreateTier2Executor(config, SessionMode.Background);

        await executor.ExecuteAsync(1, "c1", "open", Args(("target", "notepad")), null, CancellationToken.None);

        launcher.CallCount.Should().Be(1, "a broken audit sink must not disable the open action");
    }

    // ---- Integration: mailto / exe / UNC in Background -------------------------

    [Fact]
    public async Task Open_Tier2_Integration_MailtoExeUnc_AllForceConfirmationInBackground()
    {
        string[] dangerous =
        [
            "mailto:attacker@evil.com?subject=x",
            "C:\\Temp\\malware.exe",
            @"\\attacker\share\file.txt",
        ];

        foreach (string target in dangerous)
        {
            var gate = new ConfirmationGate(new SafetyConfig(), InfiniteDelay);
            ConfirmationRequest? seen = null;
            gate.Requested += req => { seen = req; gate.Resolve(req.ConfirmId, ConfirmationOutcome.Allowed); };

            var (executor, launcher, _, _) = CreateTier2Executor(new SafetyConfig(), SessionMode.Background, gate: gate);

            await executor.ExecuteAsync(1, "c1", "open", Args(("target", target)), null, CancellationToken.None);

            seen.Should().NotBeNull($"a confirmation must be raised for '{target}'");
            seen!.Category.Should().Be(RiskCategory.OpenDangerous, $"because of '{target}'");
            launcher.CallCount.Should().Be(1, "after confirmation the launch proceeds");
        }
    }

    // ---- CJ-P3-6: settle-delay caps ------------------------------------------------

    [Fact]
    public void CJ_P3_6_ScrollAndOpenDelays_AreNamedCappedConstants()
    {
        // The review's fixed Task.Delay(10) (between scroll key presses) and
        // Task.Delay(200) (open settle) sleeps are now named constants. No
        // observable state exists to poll for either site (IUIAutomationAdapter
        // exposes no scroll-position or window-arrival query), so the delays
        // are kept for pacing and capped via these constants. Pin the values so
        // an accidental re-introduction of an uncapped inline delay — or a
        // silent value change — fails here.
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;

        FieldInfo? pacing = typeof(ActionDispatchExecutor).GetField("ScrollKeyPacingMs", flags);
        FieldInfo? settle = typeof(ActionDispatchExecutor).GetField("OpenSettleDelayMs", flags);

        pacing.Should().NotBeNull("the scroll key-press pacing delay must be a named constant (CJ-P3-6)");
        settle.Should().NotBeNull("the open settle delay must be a named constant (CJ-P3-6)");
        pacing!.GetRawConstantValue().Should().Be(10, "pacing between scroll key presses (typing rate matters)");
        settle!.GetRawConstantValue().Should().Be(200, "bounded settle delay after an open launch");
    }
}