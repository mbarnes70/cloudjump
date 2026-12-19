using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using CloudJump.Input;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Brain.Tests.Planner;

/// <summary>
/// Phase 2 hardening (P2-28): cancellation and mid-plan failure edges for the
/// real action executor. The executor handles ONE step per ExecuteAsync call —
/// the plan sequence is driven by PlannerSession — so "mid-plan cancellation"
/// here means: after step N succeeded, a cancelled token makes step N+1 fail
/// closed before anything dispatches. Same fakes as InputPlanExecutorTests;
/// no real UIA or SendInput.
/// </summary>
public class InputPlanExecutorCancellationTests
{
    private sealed class RecordingGate : IActionGate
    {
        public List<InputRequest> Requests { get; } = new();
        public GateDecision Decide(InputRequest request)
        {
            Requests.Add(request);
            return GateDecision.Allow();
        }
    }

    private sealed record Fixture(
        FakeUIAutomationAdapter Adapter,
        FakeUIAPatternDriver Driver,
        FakeInputSink Sink,
        RecordingGate Gate,
        InputService Service,
        InputPlanExecutor Executor,
        IReadOnlyList<UiaNode> Snapshot);

    private static Fixture Make()
    {
        var adapter = new FakeUIAutomationAdapter();
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new RecordingGate();
        var service = new InputService(driver, sink, gate, pacer: _ => Task.CompletedTask);
        var btn = adapter.CreateElement("OK", "Button", isInteractive: true);
        adapter.SetRootChildren(btn);
        driver.Support(btn, PatternKind.Invoke);
        var snapshot = new List<UiaNode>
        {
            new()
            {
                Index = 1, Role = btn.Role, Name = btn.Name, AutomationId = btn.AutomationId,
                RuntimeId = btn.RuntimeIdAsLong, Bounds = btn.Bounds, IsInteractive = btn.IsInteractive,
            },
        };
        var executor = new InputPlanExecutor(
            adapter, service, () => new IntPtr(0x42), () => snapshot);
        return new Fixture(adapter, driver, sink, gate, service, executor, snapshot);
    }

    private static JsonObject Click() => new();

    // ===== Cancellation mid-plan =====

    [Fact]
    public async Task CancelledMidPlan_Step2NeverDispatches_AndExecutorStaysUsable()
    {
        var f = Make();
        var step1 = await f.Executor.ExecuteAsync(1, "c1", "click", Click(), "#1", CancellationToken.None);
        Assert.Single(f.Driver.Calls);

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // planner-level cancel between step 1 and step 2

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Executor.ExecuteAsync(2, "c2", "click", Click(), "#1", cts.Token));

        // Step 2 never reached the gate, the driver or the sink.
        Assert.Single(f.Gate.Requests);
        Assert.Single(f.Driver.Calls);

        // Clean completion: exactly the executed steps are recorded, and the
        // executor still works for a fresh (non-cancelled) call.
        Assert.Single(f.Executor.GetRecordedActions());
        Assert.Equal(step1.CallId, f.Executor.GetRecordedActions()[0].CallId);

        await f.Executor.ExecuteAsync(3, "c3", "done", new JsonObject(), null, CancellationToken.None);
        Assert.Equal(2, f.Executor.GetRecordedActions().Count);
    }

    [Fact]
    public async Task CancelledBeforeFirstStep_NothingExecutes_AndNoActionRecorded()
    {
        var f = Make();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Executor.ExecuteAsync(1, "c1", "click", Click(), "#1", cts.Token));

        Assert.Empty(f.Gate.Requests);
        Assert.Empty(f.Driver.Calls);
        Assert.Empty(f.Sink.PostedMouseClicks);
        Assert.Empty(f.Executor.GetRecordedActions()); // the throw precedes the record
    }

    /// <summary>
    /// Documents the :169-class sync block ('wait' path, line ~143:
    /// Task.Delay(...).GetAwaiter().GetResult()). Under cancellation the
    /// cancelled delay's GetResult() surfaces TaskCanceledException (an
    /// OperationCanceledException) — no AggregateException wrap, no hang.
    /// </summary>
    [Fact]
    public async Task CancelledDuringWait_SyncBlock_SurfacesOperationCanceled_NoHang()
    {
        var f = Make();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(50);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Executor.ExecuteAsync(1, "w1", "wait", new JsonObject { ["ms"] = MaxWaitCapMs }, null, cts.Token));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10_000, "wait+cancel must not hang");
        Assert.Empty(f.Gate.Requests); // wait touches nothing
    }

    private const int MaxWaitCapMs = InputPlanExecutor.MaxWaitMs; // 5000

    // ===== Step that throws: fail-closed, later state untouched =====

    [Fact]
    public async Task FailingStep_StopsCleanly_LaterDispatchNeverHappens()
    {
        var f = Make();
        // Out-of-range ref: fails inside RequireElement before any dispatch.
        var ex = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            f.Executor.ExecuteAsync(1, "c1", "click", Click(), "#9", CancellationToken.None));

        Assert.Contains("not found", ex.Reason);
        Assert.Empty(f.Driver.Calls);
        Assert.Empty(f.Sink.PostedMouseClicks);
        // Documented failure mode: the failed step IS recorded for the replay log...
        var recorded = f.Executor.GetRecordedActions();
        Assert.Single(recorded);
        Assert.Equal("c1", recorded[0].CallId);
        // ...and the executor remains usable for the next step of a (hypothetical) retry.
        await f.Executor.ExecuteAsync(2, "c2", "click", Click(), "#1", CancellationToken.None);
        Assert.Equal(2, f.Executor.GetRecordedActions().Count);
    }

    [Fact]
    public async Task FailingStep_ThenCancelledToken_NextCallStillFailsClosed()
    {
        var f = Make();
        await Assert.ThrowsAsync<PlanExecutionException>(() =>
            f.Executor.ExecuteAsync(1, "c1", "click", Click(), "#7", CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Executor.ExecuteAsync(2, "c2", "click", Click(), "#1", cts.Token));

        // Cancellation check runs before argument validation: nothing dispatched,
        // only the failed step recorded.
        Assert.Empty(f.Driver.Calls);
        Assert.Single(f.Executor.GetRecordedActions());
    }

    // ===== Timeout / expiry =====

    /// <summary>
    /// The executor has NO plan-deadline/expiry concept of its own — the only
    /// time bound is the 'wait' ms cap (MaxWaitMs). This documents that: a
    /// wait above the cap fails closed as a PlanExecutionException, and a
    /// wait at the cap is accepted. Plan expiry is PlannerSession's concern.
    /// </summary>
    [Fact]
    public async Task NoPlanDeadline_WaitCapIsTheOnlyTimeBound()
    {
        var f = Make();
        var over = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            f.Executor.ExecuteAsync(1, "w1", "wait", new JsonObject { ["ms"] = InputPlanExecutor.MaxWaitMs + 1 }, null, CancellationToken.None));
        Assert.Contains("cap", over.Reason);

        var negative = await Assert.ThrowsAsync<PlanExecutionException>(() =>
            f.Executor.ExecuteAsync(2, "w2", "wait", new JsonObject { ["ms"] = -1 }, null, CancellationToken.None));
        Assert.Contains(">= 0", negative.Reason);
    }

    // ===== Edge: empty plan / single-step plan =====

    /// <summary>An "empty plan" is simply zero ExecuteAsync calls: nothing recorded, nothing touched.</summary>
    [Fact]
    public void EmptyPlan_NoCalls_NothingRecorded_NothingTouched()
    {
        var f = Make();
        Assert.Empty(f.Executor.GetRecordedActions());
        Assert.Empty(f.Gate.Requests);
        Assert.Empty(f.Driver.Calls);
        Assert.Empty(f.Sink.PostedMouseClicks);
        Assert.Empty(f.Sink.PostedKeys);
    }

    [Fact]
    public async Task SingleStepPlan_Done_CompletesWithoutAnyInput()
    {
        var f = Make();
        var action = await f.Executor.ExecuteAsync(1, "c1", "done", new JsonObject(), null, CancellationToken.None);
        Assert.Equal("done", action.ActionType);
        Assert.Single(f.Executor.GetRecordedActions());
        Assert.Empty(f.Gate.Requests); // session control dispatches no input
        Assert.Empty(f.Driver.Calls);
    }

    [Fact]
    public async Task SingleStepPlan_Click_ExecutesExactlyOnce()
    {
        var f = Make();
        await f.Executor.ExecuteAsync(1, "c1", "click", Click(), "#1", CancellationToken.None);
        var call = Assert.Single(f.Driver.Calls);
        Assert.Equal(PatternKind.Invoke, call.Kind);
        Assert.Single(f.Executor.GetRecordedActions());
    }
}
