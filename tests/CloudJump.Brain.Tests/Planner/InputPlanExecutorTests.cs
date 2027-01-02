using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using CloudJump.Input;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Brain.Tests.Planner;

/// <summary>
/// Unit tests for the real action executor (P2-8). Everything runs on
/// FakeUIAutomationAdapter / FakeUIAPatternDriver / FakeInputSink — no real
/// UIA or SendInput in unit tests.
/// </summary>
public class InputPlanExecutorTests
{
    /// <summary>Gate that records every request before deciding (for mode/tag assertions).</summary>
    private sealed class RecordingGate : IActionGate
    {
        public List<InputRequest> Requests { get; } = new();
        public bool Veto { get; set; }

        public GateDecision Decide(InputRequest request)
        {
            Requests.Add(request);
            return Veto ? GateDecision.Veto("test veto") : GateDecision.Allow();
        }
    }

    private sealed record Fixture(
        FakeUIAutomationAdapter Adapter,
        FakeUIAPatternDriver Driver,
        FakeInputSink Sink,
        RecordingGate Gate,
        InputService Service,
        InputPlanExecutor Executor);

    private static Fixture Make(Func<IReadOnlyList<UiaNode>?>? snapshot = null)
    {
        var adapter = new FakeUIAutomationAdapter();
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new RecordingGate();
        var service = new InputService(driver, sink, gate, pacer: _ => Task.CompletedTask);
        IntPtr window = new(0x42);
        var executor = new InputPlanExecutor(
            adapter, service,
            rootWindowProvider: () => window,
            snapshotProvider: snapshot is null ? null : () => snapshot());
        return new Fixture(adapter, driver, sink, gate, service, executor);
    }

    /// <summary>Builds a snapshot node list matching the fake tree in walk order.</summary>
    private static IReadOnlyList<UiaNode> SnapshotFrom(params FakeElement[] elements)
    {
        var nodes = new List<UiaNode>();
        foreach (var el in elements)
        {
            nodes.Add(new UiaNode
            {
                Index = nodes.Count + 1,
                Role = el.Role,
                Name = el.Name,
                AutomationId = el.AutomationId,
                RuntimeId = el.RuntimeIdAsLong,
                Bounds = el.Bounds,
                IsInteractive = el.IsInteractive,
            });
        }
        return nodes;
    }

    private static InputPlanExecutor executor(Fixture f) =>
        new(f.Adapter, f.Service, () => new IntPtr(0x42));

    // ===== Happy path =====

    [Fact]
    public async Task Click_ResolvesRef_AndInvokesThroughInputService()
    {
        var f = Make();
        var btn = f.Adapter.CreateElement("OK", "Button", isInteractive: true);
        f.Adapter.SetRootChildren(btn);
        f.Driver.Support(btn, PatternKind.Invoke);
        var snapshot = SnapshotFrom(btn);

        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);
        var action = await executor.ExecuteAsync(1, "c1", "click", new JsonObject(), "#1", CancellationToken.None);

        Assert.True(action.TimestampMs > 0);
        Assert.Equal("#1", action.ElementRef);
        var call = Assert.Single(f.Driver.Calls);
        Assert.Equal(PatternKind.Invoke, call.Kind);
        Assert.Equal(btn.NativeHandle, call.Element);
    }

    [Fact]
    public async Task Type_DispatchesSetValue_WithText()
    {
        var f = Make();
        var box = f.Adapter.CreateElement("Search", "Edit");
        f.Adapter.SetRootChildren(box);
        f.Driver.Support(box, PatternKind.Value);
        var snapshot = SnapshotFrom(box);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["text"] = "hello" };
        await executor.ExecuteAsync(1, "c2", "type", args, "#1", CancellationToken.None);

        Assert.Equal(1, f.Driver.SetValueCount);
        Assert.Equal("hello", f.Driver.SetValueCalls[0]);
    }

    [Fact]
    public async Task Press_SingleKey_PostsToTargetWindow()
    {
        var f = Make(); // no elementRef: press anchors on the window root
        var args = new JsonObject { ["keys"] = "enter" };
        await executor(f).ExecuteAsync(1, "c3", "press", args, null, CancellationToken.None);

        Assert.Contains(f.Sink.PostedKeys, p => p.Vk == 0x0D && !p.KeyUp);
        Assert.Contains(f.Sink.PostedKeys, p => p.Vk == 0x0D && p.KeyUp);
    }

    [Fact]
    public async Task Wait_CompletesWithinCap_AndRecordsNothing()
    {
        var f = Make();
        await executor(f).ExecuteAsync(1, "c4", "wait", new JsonObject { ["ms"] = 1 }, null, CancellationToken.None);
        Assert.Empty(f.Driver.Calls);
        Assert.Empty(f.Sink.PostedKeys);
    }

    // ===== Fail-closed: element refs =====

    [Fact]
    public async Task StaleRef_RuntimeIdNoLongerResolves_FailsStepWithClearReason()
    {
        var gone = new UiaNode { Index = 1, RuntimeId = 999, Bounds = new System.Drawing.Rectangle(0, 0, 10, 10) };
        var f = Make();
        var exec = new InputPlanExecutor(f.Adapter, f.Service,
            () => new IntPtr(0x42), () => (IReadOnlyList<UiaNode>)new[] { gone });

        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "c5", "click", new JsonObject(), "#1", CancellationToken.None));
        var plan = ex;
        Assert.Contains("stale", plan.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Driver.Calls); // nothing was dispatched
        Assert.Single(exec.GetRecordedActions()); // failed attempt still recorded
    }

    [Fact]
    public async Task OutOfRangeRef_FailsStep()
    {
        var f = Make(() => SnapshotFrom()); // empty snapshot
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            f.Executor.ExecuteAsync(1, "c6", "click", new JsonObject(), "#3", CancellationToken.None));
        Assert.Contains("not found", ex.Reason);
    }

    [Fact]
    public async Task MalformedRef_FailsStep()
    {
        var f = Make();
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor(f).ExecuteAsync(1, "c7", "click", new JsonObject(), "the button", CancellationToken.None));
        Assert.Contains("malformed", ex.Reason);
    }

    // ===== Fail-closed: gate veto / stop =====

    [Fact]
    public async Task GateVeto_PropagatesAsStoppedStep_NotSwallowed()
    {
        var f = Make();
        f.Gate.Veto = true;
        var btn = f.Adapter.CreateElement("OK", "Button");
        f.Adapter.SetRootChildren(btn);
        var snapshot = SnapshotFrom(btn);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "c8", "click", new JsonObject(), "#1", CancellationToken.None));
        var plan = ex;
        Assert.Contains("vetoed", plan.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Driver.Calls); // screen untouched
        Assert.Single(executor.GetRecordedActions());
    }

    [Fact]
    public async Task Cancellation_PropagatesAsOperationCanceled()
    {
        var f = Make();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            executor(f).ExecuteAsync(1, "c9", "click", new JsonObject(), "#1", cts.Token));
    }

    [Fact]
    public async Task UnsupportedTool_FailsStep_NeverFallsBackToCoordinates()
    {
        var f = Make();
        foreach (var tool in new[] { "drag", "open", "teleport" })
        {
            var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
                executor(f).ExecuteAsync(1, "cx", tool, new JsonObject(), "#1", CancellationToken.None));
            Assert.NotNull(ex);
        }
        Assert.Empty(f.Sink.PostedMouseClicks); // no coordinate fallback
        Assert.Empty(f.Driver.Calls);
    }

    // ===== Scroll =====

    [Fact]
    public async Task Scroll_ValidDirectionAndAmount_DispatchesBackgroundRequest()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 5 };
        await exec.ExecuteAsync(1, "s1", "scroll", args, "#1", CancellationToken.None);

        Assert.Equal(1, f.Driver.ScrollCount);
        Assert.Contains((ScrollDirection.Down, 5), f.Driver.ScrollCalls);
        var req = Assert.Single(f.Gate.Requests);
        Assert.Equal(InputActionKind.Scroll, req.Kind);
        Assert.Equal(InputMode.Background, req.Mode);
        Assert.Equal(el.NativeHandle, req.Element?.NativeHandle);
        Assert.Equal(ScrollDirection.Down, req.ScrollDirection);
        Assert.Equal(5, req.ScrollAmount);
    }

    [Fact]
    public async Task Scroll_UpDirection_DispatchesCorrectly()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "up", ["amount"] = 3 };
        await exec.ExecuteAsync(1, "s2", "scroll", args, "#1", CancellationToken.None);

        Assert.Contains((ScrollDirection.Up, 3), f.Driver.ScrollCalls);
        Assert.Equal(ScrollDirection.Up, f.Gate.Requests[0].ScrollDirection);
    }

    [Fact]
    public async Task Scroll_LeftDirection_DispatchesCorrectly()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "left", ["amount"] = 2 };
        await exec.ExecuteAsync(1, "s3", "scroll", args, "#1", CancellationToken.None);

        Assert.Contains((ScrollDirection.Left, 2), f.Driver.ScrollCalls);
        Assert.Equal(ScrollDirection.Left, f.Gate.Requests[0].ScrollDirection);
    }

    [Fact]
    public async Task Scroll_RightDirection_DispatchesCorrectly()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "right", ["amount"] = 4 };
        await exec.ExecuteAsync(1, "s4", "scroll", args, "#1", CancellationToken.None);

        Assert.Contains((ScrollDirection.Right, 4), f.Driver.ScrollCalls);
        Assert.Equal(ScrollDirection.Right, f.Gate.Requests[0].ScrollDirection);
    }

    [Fact]
    public async Task Scroll_DefaultAmount3_WhenOmitted()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down" };
        await exec.ExecuteAsync(1, "s5", "scroll", args, "#1", CancellationToken.None);

        Assert.Equal(3, f.Gate.Requests[0].ScrollAmount);
    }

    [Fact]
    public async Task Scroll_Amount1_Accepted()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 1 };
        await exec.ExecuteAsync(1, "s6", "scroll", args, "#1", CancellationToken.None);

        Assert.Equal(1, f.Driver.ScrollCount);
        Assert.Contains((ScrollDirection.Down, 1), f.Driver.ScrollCalls);
        Assert.Equal(ScrollDirection.Down, f.Gate.Requests[0].ScrollDirection);
        Assert.Equal(1, f.Gate.Requests[0].ScrollAmount);
    }

    [Fact]
    public async Task Scroll_Amount20_Accepted()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "up", ["amount"] = 20 };
        await exec.ExecuteAsync(1, "s7", "scroll", args, "#1", CancellationToken.None);

        Assert.Equal(1, f.Driver.ScrollCount);
        Assert.Contains((ScrollDirection.Up, 20), f.Driver.ScrollCalls);
        Assert.Equal(ScrollDirection.Up, f.Gate.Requests[0].ScrollDirection);
        Assert.Equal(20, f.Gate.Requests[0].ScrollAmount);
    }

    // ===== Fail-closed: invalid arguments =====

    [Fact]
    public async Task Scroll_InvalidDirection_ThrowsPlanExecutionException()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "sideways", ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s8", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("direction must be up/down/left/right", ex.Reason);
        Assert.Empty(f.Driver.Calls);
    }

    [Fact]
    public async Task Scroll_AmountZero_ThrowsPlanExecutionException()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 0 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s9", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("between 1 and 20", ex.Reason);
        Assert.Empty(f.Driver.Calls);
    }

    [Fact]
    public async Task Scroll_Amount21_ThrowsPlanExecutionException()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 21 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s10", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("between 1 and 20", ex.Reason);
        Assert.Empty(f.Driver.Calls);
    }

    [Fact]
    public async Task Scroll_MissingDirection_ThrowsPlanExecutionException()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s11", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("direction", ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Driver.Calls);
    }

    // ===== Fail-closed: unsupported patterns =====

    [Fact]
    public async Task Scroll_Fails_WhenPatternNotSupported()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        // No Scroll support
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s12", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("Scroll failed", ex.Reason);
        Assert.Empty(f.Driver.Calls);
        Assert.Empty(f.Sink.AllSentRecords);
    }

    [Fact]
    public async Task Scroll_Fails_WhenDriverCallFails()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        f.Driver.Support(el, PatternKind.Scroll);
        f.Driver.MakeCallsFail = true;
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s13", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("Scroll failed", ex.Reason);
        Assert.Single(exec.GetRecordedActions());
    }

    // ===== Scroll: stale element refs =====

    [Fact]
    public async Task Scroll_StaleRef_FailsStepWithClearReason()
    {
        var gone = new UiaNode { Index = 1, RuntimeId = 999, Bounds = new System.Drawing.Rectangle(0, 0, 10, 10) };
        var f = Make();
        var exec = new InputPlanExecutor(f.Adapter, f.Service,
            () => new IntPtr(0x42), () => (IReadOnlyList<UiaNode>)new[] { gone });

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s14", "scroll", args, "#1", CancellationToken.None));
        Assert.Contains("stale", ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Driver.Calls);
    }

    [Fact]
    public async Task Scroll_ElementVanishesBetweenSnapshotAndAction_FailsCleanly()
    {
        var f = Make();
        var el = f.Adapter.CreateElement("list", "List", isInteractive: true);
        f.Adapter.SetRootChildren(el);
        var snapshot = SnapshotFrom(el);
        var exec = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        // Make element vanish after snapshot by clearing children
        f.Adapter.SetRootChildren(); // empty

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            exec.ExecuteAsync(1, "s15", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("Scroll failed", ex.Reason);
        Assert.Empty(f.Driver.Calls);
    }

    // ===== Tag / mode contract =====

    [Fact]
    public async Task EveryRequest_IsBackground_AndUsesDefaultTaggedService()
    {
        var f = Make();
        var btn = f.Adapter.CreateElement("OK", "Button");
        f.Adapter.SetRootChildren(btn);
        f.Driver.Support(btn, PatternKind.Invoke);
        var snapshot = SnapshotFrom(btn);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        await executor.ExecuteAsync(1, "t1", "click", new JsonObject(), "#1", CancellationToken.None);
        await executor.ExecuteAsync(1, "t2", "type", new JsonObject { ["text"] = "hi" }, "#1", CancellationToken.None);
        await executor.ExecuteAsync(1, "t3", "press", new JsonObject { ["keys"] = "tab" }, null, CancellationToken.None);

        Assert.Equal(3, f.Gate.Requests.Count);
        Assert.All(f.Gate.Requests, r => Assert.Equal(InputMode.Background, r.Mode));
        // The executor never constructs its own tag: it dispatches through the
        // default-tagged InputService, so takeover detection can ignore our input.
        Assert.Equal(0x434A_0002u, InputService.DefaultTag);
        Assert.True(ReferenceEquals(executor.Input, f.Service));
    }

    // ===== Mode forwarding tests (CJ-CORE-6) =====

    [Fact]
    public async Task DriveMode_ForwardsMode_IntoRequests_AndUsesDrivePath()
    {
        var f = Make();
        var btn = f.Adapter.CreateElement("OK", "Button", isInteractive: true);
        f.Adapter.SetRootChildren(btn);
        f.Driver.Support(btn, PatternKind.Invoke); // but Drive mode bypasses the driver
        var snapshot = SnapshotFrom(btn);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        // Set Drive mode
        executor.Mode = InputMode.Drive;

        await executor.ExecuteAsync(1, "t1", "click", new JsonObject(), "#1", CancellationToken.None);

        // Request should have Drive mode
        Assert.Single(f.Gate.Requests);
        Assert.Equal(InputMode.Drive, f.Gate.Requests[0].Mode);

        // CJ-P0-3 (target guard): the ONLY UIA pattern call in Drive mode is the
        // SetFocus precheck — the click itself travels as SendInput, not Invoke.
        Assert.NotEmpty(f.Driver.Calls);
        Assert.All(f.Driver.Calls, c => Assert.Equal(PatternKind.Focus, c.Kind));

        // CJ-P0-3: click = ONE coordinate batch, Move(abs) BEFORE the button
        // press (never a bare down/up at the current cursor position).
        var batch = Assert.Single(f.Sink.CoordinateSendInputsCalls);
        Assert.Equal(3, batch.Records.Count);
        Assert.True(batch.Records[0].IsMove);
        Assert.True(batch.Records[1].IsDown);
        Assert.False(batch.Records[2].IsDown);
    }

    [Fact]
    public async Task DriveMode_Press_ForwardsModeAndUsesDrivePath()
    {
        var f = Make();
        var btn = f.Adapter.CreateElement("OK", "Button", isInteractive: true);
        f.Adapter.SetRootChildren(btn);
        var snapshot = SnapshotFrom(btn);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        executor.Mode = InputMode.Drive;

        var args = new JsonObject { ["keys"] = "enter" };
        await executor.ExecuteAsync(1, "t1", "press", args, "#1", CancellationToken.None);

        Assert.Single(f.Gate.Requests);
        Assert.Equal(InputMode.Drive, f.Gate.Requests[0].Mode);

        // Drive mode press sends raw key events via SendInput:
        // down batch, then up batch (two calls, one record each —
        // the split lets Hold send only the down and defer the up).
        Assert.Equal(2, f.Sink.SendInputsCalls.Count);
        Assert.All(f.Sink.SendInputsCalls, c => Assert.Single(c.Records));
        Assert.True(f.Sink.SendInputsCalls[0].Records[0].IsDown);
        Assert.False(f.Sink.SendInputsCalls[1].Records[0].IsDown);
    }

    [Fact]
    public async Task DriveMode_Scroll_FailsClosed_NoDrivePathForScroll()
    {
        var f = Make();
        var list = f.Adapter.CreateElement("List", "List", isInteractive: true);
        f.Adapter.SetRootChildren(list);
        var snapshot = SnapshotFrom(list);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        executor.Mode = InputMode.Drive;

        var args = new JsonObject { ["direction"] = "down", ["amount"] = 3 };
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor.ExecuteAsync(1, "t1", "scroll", args, "#1", CancellationToken.None));

        Assert.Contains("drive mode", ex.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.Sink.SendInputsCalls); // no fallback to coordinates
    }

    [Fact]
    public async Task CancelledToken_PropagatesToInputService_DuringDispatch()
    {
        // This test verifies that a pre-cancelled token causes OCE during dispatch.
        // In the old implementation, CancellationToken.None was passed to ExecuteAsync,
        // so a cancelled token would never be observed.
        var f = Make();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var btn = f.Adapter.CreateElement("OK", "Button", isInteractive: true);
        f.Adapter.SetRootChildren(btn);
        var snapshot = SnapshotFrom(btn);
        var executor = new InputPlanExecutor(f.Adapter, f.Service, () => new IntPtr(0x42), () => snapshot);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            executor.ExecuteAsync(1, "t1", "click", new JsonObject(), "#1", cts.Token));

        // Nothing should have been dispatched
        Assert.Empty(f.Gate.Requests);
        Assert.Empty(f.Sink.SendInputsCalls);
        Assert.Empty(f.Executor.GetRecordedActions()); // throw happens before recording
    }

    // ===== ParseKeyWithModifiers: symbol keys (CJ-P1-3F) =====

    [Theory]
    [InlineData("ctrl+=", 0xBB, 1)]
    [InlineData("ctrl+-", 0xBD, 1)]
    [InlineData("ctrl+shift+=", 0xBB, 1 | 2)]
    [InlineData("ctrl+alt+-", 0xBD, 1 | 4)]
    [InlineData("ctrl+," , 0xBC, 1)]
    [InlineData("ctrl+.", 0xBE, 1)]
    [InlineData("ctrl+/", 0xBF, 1)]
    public async Task Press_SymbolKey_ParsesCorrectly(string keys, uint expectedMainVk, int expectedModifierMask)
    {
        var f = Make();
        var args = new JsonObject { ["keys"] = keys };
        await executor(f).ExecuteAsync(1, "k1", "press", args, null, CancellationToken.None);

        // Main key: down then up
        uint mainVk = expectedMainVk;
        bool foundMainDown = false, foundMainUp = false;
        foreach (var p in f.Sink.PostedKeys)
        {
            if (p.Vk == mainVk && !p.KeyUp) foundMainDown = true;
            if (p.Vk == mainVk && p.KeyUp) foundMainUp = true;
        }
        Assert.True(foundMainDown, $"Main key down (VK={mainVk:X}) not found in PostedKeys: {string.Join(", ", f.Sink.PostedKeys)}");
        Assert.True(foundMainUp, $"Main key up (VK={mainVk:X}) not found in PostedKeys: {string.Join(", ", f.Sink.PostedKeys)}");

        // Modifier keys: check each expected modifier (KeyModifiers bits: Ctrl=1, Shift=2, Alt=4, Win=8)
        if ((expectedModifierMask & 1) != 0) // Ctrl
        {
            bool foundCtrlDown = false, foundCtrlUp = false;
            foreach (var p in f.Sink.PostedKeys)
            {
                if (p.Vk == 0x11 && !p.KeyUp) foundCtrlDown = true;
                if (p.Vk == 0x11 && p.KeyUp) foundCtrlUp = true;
            }
            Assert.True(foundCtrlDown, "Ctrl down not found");
            Assert.True(foundCtrlUp, "Ctrl up not found");
        }
        if ((expectedModifierMask & 2) != 0) // Shift
        {
            bool foundShiftDown = false, foundShiftUp = false;
            foreach (var p in f.Sink.PostedKeys)
            {
                if (p.Vk == 0x10 && !p.KeyUp) foundShiftDown = true;
                if (p.Vk == 0x10 && p.KeyUp) foundShiftUp = true;
            }
            Assert.True(foundShiftDown, "Shift down not found");
            Assert.True(foundShiftUp, "Shift up not found");
        }
        if ((expectedModifierMask & 4) != 0) // Alt
        {
            bool foundAltDown = false, foundAltUp = false;
            foreach (var p in f.Sink.PostedKeys)
            {
                if (p.Vk == 0x12 && !p.KeyUp) foundAltDown = true;
                if (p.Vk == 0x12 && p.KeyUp) foundAltUp = true;
            }
            Assert.True(foundAltDown, "Alt down not found");
            Assert.True(foundAltUp, "Alt up not found");
        }
    }

    [Theory]
    [InlineData("ctrl+[")]
    [InlineData("ctrl+]")]
    [InlineData("ctrl+`")]
    [InlineData("ctrl+\\")]
    [InlineData("ctrl+;")]
    [InlineData("ctrl+'")]
    public async Task Press_UnknownSymbolKey_ThrowsPlanExecutionException(string keys)
    {
        var f = Make();
        var args = new JsonObject { ["keys"] = keys };

        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            executor(f).ExecuteAsync(1, "k2", "press", args, null, CancellationToken.None));

        Assert.Contains("unknown key", ex.Reason);
        Assert.Contains(keys.Split('+')[^1], ex.Reason); // the unknown key symbol appears in message
    }
}