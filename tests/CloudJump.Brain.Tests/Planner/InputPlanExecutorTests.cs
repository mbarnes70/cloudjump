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

    private static InputPlanExecutor executor(Fixture f) =>
        new(f.Adapter, f.Service, () => new IntPtr(0x42));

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
        foreach (var tool in new[] { "scroll", "drag", "open", "teleport" })
        {
            var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
                executor(f).ExecuteAsync(1, "cx", tool, new JsonObject(), "#1", CancellationToken.None));
            Assert.NotNull(ex);
        }
        Assert.Empty(f.Sink.PostedMouseClicks); // no coordinate fallback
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
}
