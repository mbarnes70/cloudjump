using System;
using System.Collections.Generic;
using System.Drawing;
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
/// V1.1 D-phase2b: coordinate-input dispatch tests for ActionDispatchExecutor.
/// Headless only — real InputService over FakeInputSink + mocked UIA adapter,
/// fakes for the action gate. No live UIA, no VM, no real process launches.
///
/// Pins the task's 7 required scenarios:
///  1. Drive coordinate-scroll preference (coordinate path used, wheel sign pinned)
///  2. Scroll fallback when the kill-switch is OFF (keyboard path)
///  3. Scroll fallback when the gated entry rejects (keyboard path)
///  4. Background mode unchanged (keyboard pinned, coordinate never attempted)
///  5. Drag happy sequence (DOWN / MOVE... / UP order + tag)
///  6. Drag truncation => compensating button-up + failure reported
///  7. Drag cancellation => compensating button-up + rethrow
/// </summary>
public class CoordinateInputDispatchTests
{
    // Element #1: rect (100,200)-(160,240) => center (130,220)
    // Element #2: rect (300,400)-(360,440) => center (330,420)
    private const long RuntimeId1 = 0x0000_0001_0000_0001L;
    private const long RuntimeId2 = 0x0000_0002_0000_0002L;

    // Moq expression-tree predicate helper (null-propagation is not allowed in trees).
    private static bool KeysAre(JsonObject jo, string expected)
    {
        var node = jo["keys"];
        return node is not null && node.GetValue<string>() == expected;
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

    private sealed class StubAdvisor : IRiskAdvisor
    {
        public Task<RiskAssessment?> AdviseAsync(ActionIntent intent, CancellationToken ct = default)
            => Task.FromResult<RiskAssessment?>(new RiskAssessment
            {
                Category = RiskCategory.None,
                NeedsConfirmation = false
            });
    }

    /// <summary>Gate that vetoes every coordinate-input request (fallback test).</summary>
    private sealed class RejectingGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Veto("test: gate rejects coordinate input");
    }

    /// <summary>
    /// Gate that cancels the caller's token on its FIRST Decide (simulating
    /// cancellation arriving while the coordinate batch is in flight) and
    /// allows afterwards (so the compensating release — sent with
    /// CancellationToken.None — still passes the gate).
    /// </summary>
    private sealed class CancelOnFirstDecideGate : IActionGate
    {
        private readonly CancellationTokenSource _cts;
        private int _calls;

        public CancelOnFirstDecideGate(CancellationTokenSource cts) => _cts = cts;

        public GateDecision Decide(InputRequest request)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                _cts.Cancel(); // cancellation lands at ThrowIfCancellationRequested inside the gated entry
            return GateDecision.Allow();
        }
    }

    private sealed class Fixture
    {
        public required ActionDispatchExecutor Executor { get; init; }
        public required FakeInputSink Sink { get; init; }
        public required Mock<IDryRunExecutor> Inner { get; init; }
    }

    private static Fixture CreateFixture(
        SessionMode mode,
        bool coordinateInputEnabled,
        IActionGate? inputGate = null)
    {
        var sink = new FakeInputSink();
        var inputService = new InputService(
            Mock.Of<IUIAPatternDriver>(),
            sink,
            inputGate ?? new PermissiveGate(),
            charPaceMs: 0,
            pacer: _ => Task.CompletedTask);
        inputService.CoordinateInputEnabled = coordinateInputEnabled;

        // Kill switch OFF: these tests isolate input-dispatch routing; kill-switch
        // arming is Safety's own contract (covered in Safety.Tests). The CR-V2 gate
        // veto refuses Drive input when the kill switch is enabled but no monitor is
        // armed, so a monitorless dispatch fixture must not opt into that requirement.
        var config = new SafetyConfig { DriveOptIn = true, KillSwitchEnabled = false };
        var safety = new SafetyService(
            config: config,
            initialMode: mode,
            confirmationGate: new ConfirmationGate(config, (ms, ct) => Task.Delay(1, ct)),
            riskAdvisor: new StubAdvisor());

        var adapter = new Mock<IUIAutomationAdapter>();
        var el1 = new Mock<IUIElement>();
        var el2 = new Mock<IUIElement>();
        adapter.Setup(a => a.GetElementByRuntimeId(It.Is<int[]>(x => x.Length == 2 && x[0] == 1))).Returns(el1.Object);
        adapter.Setup(a => a.GetElementByRuntimeId(It.Is<int[]>(x => x.Length == 2 && x[0] == 2))).Returns(el2.Object);
        adapter.Setup(a => a.GetRuntimeIdAsLong(el1.Object)).Returns(RuntimeId1);
        adapter.Setup(a => a.GetRuntimeIdAsLong(el2.Object)).Returns(RuntimeId2);
        adapter.Setup(a => a.GetBoundingRectangle(el1.Object)).Returns(new Rectangle(100, 200, 60, 40));
        adapter.Setup(a => a.GetBoundingRectangle(el2.Object)).Returns(new Rectangle(300, 400, 60, 40));

        var nodes = new List<UiaNode>
        {
            new() { Index = 1, Role = "Button", Name = "Start", RuntimeId = RuntimeId1, Bounds = new Rectangle(100, 200, 60, 40) },
            new() { Index = 2, Role = "Button", Name = "End", RuntimeId = RuntimeId2, Bounds = new Rectangle(300, 400, 60, 40) },
        };

        var inner = new Mock<IDryRunExecutor>();
        var executor = new ActionDispatchExecutor(
            inner.Object,
            safety,
            adapter.Object,
            () => new IntPtr(0x1234),
            processLauncher: _ => null, // never launch anything in tests
            sessionIdProvider: null,
            inputService: inputService,
            snapshotProvider: () => nodes);

        return new Fixture { Executor = executor, Sink = sink, Inner = inner };
    }

    // ===== 1. Drive coordinate-scroll preference =====

    [Fact]
    public async Task Scroll_DriveMode_CoordinateInputEnabled_UsesCoordinatePath_WithPinnedWheelSign()
    {
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true);
        var args = Args(("direction", "down"), ("amount", 2));

        await f.Executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        // Coordinate path used exactly once; keyboard fallback never ran.
        f.Sink.CoordinateSendInputsCalls.Should().HaveCount(1);
        var call = f.Sink.CoordinateSendInputsCalls[0];
        call.Records.Should().HaveCount(2);

        // Move to the element center first...
        call.Records[0].IsMove.Should().BeTrue();
        call.Records[0].X.Should().Be(130);
        call.Records[0].Y.Should().Be(220);

        // ...then the wheel record. Wheel sign pinned: direction "down" => NEGATIVE
        // delta (positive = forward/away = scroll up), 120 per notch x amount 2.
        call.Records[1].IsDown.Should().BeFalse();
        call.Records[1].IsMove.Should().BeFalse();
        call.Records[1].WheelDelta.Should().Be(-240);

        // Every record carries the drive tag.
        call.DExtraInfo.Should().Be(InputService.DefaultTag);

        // Up-scroll pins the opposite sign.
        var f2 = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true);
        await f2.Executor.ExecuteAsync(1, "call-1", "scroll", Args(("direction", "up"), ("amount", 1)), "#1", CancellationToken.None);
        f2.Sink.CoordinateSendInputsCalls.Should().HaveCount(1);
        f2.Sink.CoordinateSendInputsCalls[0].Records[1].WheelDelta.Should().Be(120);

        // Keyboard path untouched in both cases.
        f.Inner.Verify(e => e.ExecuteAsync(
            It.IsAny<int>(), It.IsAny<string>(), "press", It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        f2.Inner.Verify(e => e.ExecuteAsync(
            It.IsAny<int>(), It.IsAny<string>(), "press", It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ===== 2. Kill-switch OFF => keyboard fallback =====

    [Fact]
    public async Task Scroll_DriveMode_KillSwitchOff_FallsBackToKeyboardPath()
    {
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: false);
        var args = Args(("direction", "down"), ("amount", 2));

        await f.Executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        // No coordinate records sent at all...
        f.Sink.CoordinateSendInputsCalls.Should().BeEmpty();

        // ...keyboard path ran: two PageDown presses through the inner executor.
        f.Inner.Verify(e => e.ExecuteAsync(
            1,
            It.Is<string>(id => id == "#1-scroll-0" || id == "#1-scroll-1"),
            "press",
            It.Is<JsonObject>(jo => KeysAre(jo, "pagedown")),
            "#1",
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ===== 3. Gated entry rejects => keyboard fallback =====

    [Fact]
    public async Task Scroll_DriveMode_GatedEntryRejects_FallsBackToKeyboardPath()
    {
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true, inputGate: new RejectingGate());
        var args = Args(("direction", "down"), ("amount", 1));

        await f.Executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        // The gated entry vetoed before the sink — nothing was sent via coordinates...
        f.Sink.CoordinateSendInputsCalls.Should().BeEmpty();

        // ...and the scroll still happened via keyboard (never fail a scroll the
        // keyboard path could do).
        f.Inner.Verify(e => e.ExecuteAsync(
            1,
            "#1-scroll-0",
            "press",
            It.Is<JsonObject>(jo => KeysAre(jo, "pagedown")),
            "#1",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ===== 4. Background mode unchanged =====

    [Fact]
    public async Task Scroll_BackgroundMode_NeverAttemptsCoordinateInput_EvenWhenEnabled()
    {
        // Kill-switch ON, but the session is Background: the coordinate path is
        // Drive-only, so the keyboard path must remain the only one used.
        var f = CreateFixture(SessionMode.Background, coordinateInputEnabled: true);
        var args = Args(("direction", "down"), ("amount", 2));

        await f.Executor.ExecuteAsync(1, "call-1", "scroll", args, "#1", CancellationToken.None);

        f.Sink.CoordinateSendInputsCalls.Should().BeEmpty();
        f.Inner.Verify(e => e.ExecuteAsync(
            1,
            It.Is<string>(id => id == "#1-scroll-0" || id == "#1-scroll-1"),
            "press",
            It.Is<JsonObject>(jo => KeysAre(jo, "pagedown")),
            "#1",
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ===== 5. Drag happy sequence =====

    [Fact]
    public async Task Drag_HappyPath_DownMoveUpSequence_InOrder_WithTag()
    {
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true);
        var args = Args(("start", "#1"), ("end", "#2"), ("steps", 3));

        await f.Executor.ExecuteAsync(1, "call-1", "drag", args, null, CancellationToken.None);

        f.Sink.CoordinateSendInputsCalls.Should().HaveCount(1);
        var call = f.Sink.CoordinateSendInputsCalls[0];
        call.DExtraInfo.Should().Be(InputService.DefaultTag);

        var recs = call.Records;
        recs.Should().HaveCount(5); // DOWN + 3 interpolated MOVEs + UP

        // DOWN at the start element's center.
        recs[0].IsDown.Should().BeTrue();
        recs[0].IsMove.Should().BeFalse();
        recs[0].X.Should().Be(130);
        recs[0].Y.Should().Be(220);

        // Interpolated MOVE waypoints (t = 1/3, 2/3, 1), last one exactly at target.
        recs[1].IsMove.Should().BeTrue(); recs[1].X.Should().Be(197); recs[1].Y.Should().Be(287);
        recs[2].IsMove.Should().BeTrue(); recs[2].X.Should().Be(263); recs[2].Y.Should().Be(353);
        recs[3].IsMove.Should().BeTrue(); recs[3].X.Should().Be(330); recs[3].Y.Should().Be(420);

        // Final record is always the button-up, at the target.
        recs[4].IsDown.Should().BeFalse();
        recs[4].IsMove.Should().BeFalse();
        recs[4].X.Should().Be(330);
        recs[4].Y.Should().Be(420);

        // No keyboard fallback involved.
        f.Inner.Verify(e => e.ExecuteAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ===== 5b. Drag with planner schema (from/to) =====
    // CJ-CORE-5: Verify drag accepts 'from'/'to' as primary args (planner schema),
    // while 'start'/'end' remain as legacy fallback (for backwards compatibility).
    [Fact]
    public async Task Drag_WithFromToArgs_WorksAsExpected()
    {
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true);
        // Planner sends 'from' and 'to' (not 'start'/'end')
        var args = Args(("from", "#1"), ("to", "#2"), ("steps", 3));

        await f.Executor.ExecuteAsync(1, "call-1", "drag", args, null, CancellationToken.None);

        f.Sink.CoordinateSendInputsCalls.Should().HaveCount(1);
        var call = f.Sink.CoordinateSendInputsCalls[0];
        call.DExtraInfo.Should().Be(InputService.DefaultTag);

        var recs = call.Records;
        recs.Should().HaveCount(5); // DOWN + 3 interpolated MOVEs + UP

        // DOWN at the start element's center
        recs[0].IsDown.Should().BeTrue();
        recs[0].IsMove.Should().BeFalse();
        recs[0].X.Should().Be(130);
        recs[0].Y.Should().Be(220);

        // Final record is the button-up at target
        recs[4].IsDown.Should().BeFalse();
        recs[4].IsMove.Should().BeFalse();
        recs[4].X.Should().Be(330);
        recs[4].Y.Should().Be(420);

        // No keyboard fallback involved
        f.Inner.Verify(e => e.ExecuteAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonObject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
    // ===== 6. Drag truncation => compensating button-up + failure =====

    [Fact]
    public async Task Drag_TruncatedSendInput_DeliversCompensatingButtonUp_AndReportsFailure()
    {
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true);
        f.Sink.SendInputSucceeds = false; // every SendInputs reports truncation
        var args = Args(("start", "#1"), ("end", "#2"), ("steps", 3));

        await f.Executor
            .Invoking(e => e.ExecuteAsync(1, "call-1", "drag", args, null, CancellationToken.None))
            .Should().ThrowAsync<PlanExecutionException>()
            .WithMessage("*SendInputTruncated*");

        // First call: the full batch was attempted...
        f.Sink.CoordinateSendInputsCalls.Should().HaveCount(2); // attempt + compensation
        f.Sink.CoordinateSendInputsCalls[0].Records.Should().HaveCount(5);

        // ...and the compensating release followed: a single button-up at the
        // target position, so no failure path can leave the button held.
        var comp = f.Sink.CoordinateSendInputsCalls[1];
        comp.Records.Should().HaveCount(1);
        comp.Records[0].IsDown.Should().BeFalse(); // button-UP
        comp.Records[0].IsMove.Should().BeFalse();
        comp.Records[0].X.Should().Be(330);
        comp.Records[0].Y.Should().Be(420);
    }

    // ===== 7. Drag cancellation => compensating button-up =====

    [Fact]
    public async Task Drag_Cancellation_DeliversCompensatingButtonUp_AndRethrows()
    {
        using var cts = new CancellationTokenSource();
        var f = CreateFixture(SessionMode.Drive, coordinateInputEnabled: true, inputGate: new CancelOnFirstDecideGate(cts));
        var args = Args(("start", "#1"), ("end", "#2"), ("steps", 3));

        // Cancellation arrives while the batch is in flight (the gate cancels the
        // caller's token during its Decide); the gated entry throws OCE before the
        // sink sees the batch.
        await f.Executor
            .Invoking(e => e.ExecuteAsync(1, "call-1", "drag", args, null, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        // The compensating release was still delivered (with CancellationToken.None,
        // so the cancelled token cannot veto it): exactly one button-up at target.
        f.Sink.CoordinateSendInputsCalls.Should().HaveCount(1);
        var comp = f.Sink.CoordinateSendInputsCalls[0];
        comp.Records.Should().HaveCount(1);
        comp.Records[0].IsDown.Should().BeFalse();
        comp.Records[0].X.Should().Be(330);
        comp.Records[0].Y.Should().Be(420);
    }
}
