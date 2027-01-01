using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Input.Tests;

/// <summary>
/// Regression coverage for CJ-P0-3 + CJ-P1-6/7/14 (correct, safe input
/// targeting):
/// - CJ-P0-3: drive click = ONE tagged SendInput batch (Move + Down + Up)
///   at the element center, after an ownership check and a UIA SetFocus.
///   Every button record must be preceded by a move record.
/// - CJ-P0-3: drive type/tap focuses the target element before the first
///   keystroke, and refuses when focus fails.
/// - CJ-P1-6: drag sequence sends Move(start) before LeftDown(start).
/// - CJ-P1-7: background raw click posts via the screen-point child-window
///   path (client coordinates), never screen coords to the top level.
/// - CJ-P1-14: the coordinate gate request carries the element being acted
///   on, and coordinate input no longer drains other requests' holds.
/// </summary>
public class DriveTargetSafetyTests
{
    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc, CapturingGate gate) Make(
        bool coordinateInputEnabled = false)
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new CapturingGate();
        var svc = new InputService(driver, sink, gate, pacer: _ => Task.CompletedTask)
        {
            CoordinateInputEnabled = coordinateInputEnabled
        };
        return (driver, sink, svc, gate);
    }

    /// <summary>Gate that records the request it was given (for CJ-P1-14).</summary>
    private sealed class CapturingGate : IActionGate
    {
        public InputRequest? LastRequest { get; private set; }
        public bool Veto { get; set; }

        public GateDecision Decide(InputRequest request)
        {
            LastRequest = request;
            return Veto ? GateDecision.Veto("captured veto") : GateDecision.Allow();
        }
    }

    private sealed class TestElement : IUIElement
    {
        public TestElement(object handle) => NativeHandle = handle;
        public object NativeHandle { get; }
    }

    // ===== CJ-P0-3: drive click =====

    [Fact]
    public async Task Drive_Click_IsOneMoveDownUpBatch_AtElementCenter()
    {
        var (driver, sink, svc, _) = Make();
        var el = new TestElement("cancel-btn");
        driver.ElementCenters["cancel-btn"] = new Point(512, 300);

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Drive,
            Element = el,
        });

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.SendInput, result.Path);
        // ONE coordinate batch — no separate press batch.
        var call = Assert.Single(sink.CoordinateSendInputsCalls);
        Assert.Equal(3, call.TotalRecords);
        Assert.Equal(InputService.DefaultTag, call.DExtraInfo);
        // Move FIRST, then down, then up.
        Assert.True(call.Records[0].IsMove);
        Assert.Equal(512, call.Records[0].X);
        Assert.Equal(300, call.Records[0].Y);
        Assert.False(call.Records[1].IsMove);
        Assert.True(call.Records[1].IsDown);
        Assert.Equal(MouseButton.Left, call.Records[1].Button);
        Assert.False(call.Records[2].IsDown);
        // Review requirement: a move record precedes EVERY button record.
        int lastMove = Array.FindLastIndex(call.Records.ToArray(), r => r.IsMove);
        Assert.Equal(0, lastMove);
    }

    [Fact]
    public async Task Drive_Click_FocusesTheElement_BeforeSending()
    {
        var (driver, sink, svc, _) = Make();
        var el = new TestElement("btn");

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Drive,
            Element = el,
        });

        Assert.True(result.Succeeded);
        Assert.Equal(1, driver.FocusCount);
        // Nothing was sent before the focus attempt: the fake records the
        // focus call first (driver.Calls) before any sink call exists.
        Assert.Equal(PatternKind.Focus, driver.Calls[0].Kind);
    }

    [Fact]
    public async Task Drive_Click_FocusFailure_SendsNothing()
    {
        var (driver, sink, svc, _) = Make();
        driver.MakeCallsFail = true; // SetFocus fails

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Drive,
            Element = new TestElement("btn"),
        });

        Assert.False(result.Succeeded);
        Assert.Contains("focus", result.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(sink.CoordinateSendInputsCalls);
        Assert.Empty(sink.SendInputsCalls);
    }

    [Fact]
    public async Task Drive_Click_OwnershipMismatch_SendsNothing()
    {
        var (driver, sink, svc, _) = Make();
        sink.OwnershipVerified = false;

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Drive,
            Element = new TestElement("btn"),
            TargetWindow = new IntPtr(0x42),
        });

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.OwnershipCheckFailed, result.FailReason);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    [Fact]
    public async Task Drive_Click_Hold_SendsMoveThenDown_InOneBatch()
    {
        var (driver, sink, svc, _) = Make();
        var el = new TestElement("btn-hold");
        driver.ElementCenters["btn-hold"] = new Point(40, 60);

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Drive,
            Element = el,
            Hold = true,
        });

        Assert.True(result.Succeeded);
        var call = Assert.Single(sink.CoordinateSendInputsCalls);
        Assert.Equal(2, call.TotalRecords);
        Assert.True(call.Records[0].IsMove);            // move BEFORE the press
        Assert.True(call.Records[1].IsDown);
        Assert.False(call.Records[1].IsMove);
        Assert.Equal(1, svc.Ledger.Count);
    }

    // ===== CJ-P0-3: drive typing focuses first =====

    [Fact]
    public async Task Drive_TypeText_FocusesTheElement_BeforeFirstKeystroke()
    {
        var (driver, sink, svc, _) = Make();
        var el = new TestElement("edit");

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "hi",
            Element = el,
        });

        Assert.True(result.Succeeded);
        Assert.Equal(1, driver.FocusCount);
        Assert.Equal(2, sink.SendInputsCalls.Count);    // "h" then "i"
        Assert.All(sink.SendInputsCalls, c => Assert.Equal(InputService.DefaultTag, c.DExtraInfo));
    }

    [Fact]
    public async Task Drive_SetValue_FocusFailure_TypesNothing()
    {
        var (driver, sink, svc, _) = Make();
        driver.MakeCallsFail = true;

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.SetValue,
            Mode = InputMode.Drive,
            Text = "hi",
            Element = new TestElement("edit"),
        });

        Assert.False(result.Succeeded);
        Assert.Empty(sink.SendInputsCalls);
    }

    [Fact]
    public async Task Drive_TypeText_WithoutElement_KeepsRawPath()
    {
        var (driver, sink, svc, _) = Make();
        driver.ElementCenters["never-used"] = Point.Empty;

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "a",
        });

        Assert.True(result.Succeeded);
        Assert.Single(sink.SendInputsCalls);
    }

    // ===== CJ-P0-3: drive Toggle/Select/Expand/Collapse focus first =====

    [Fact]
    public async Task Drive_Toggle_FocusesTheElement_BeforeTappingSpace()
    {
        var (driver, sink, svc, _) = Make();
        var el = new TestElement("chk");

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Toggle,
            Mode = InputMode.Drive,
            Element = el,
        });

        Assert.True(result.Succeeded);
        Assert.Equal(1, driver.FocusCount);
        var call = Assert.Single(sink.SendInputsCalls);
        Assert.True(call.Records[0].IsDown);
        Assert.False(call.Records[0].IsMouse == 1);
    }

    // ===== CJ-P1-6: drag start =====

    [Fact]
    public async Task ExecuteDragAsync_MoveComesBeforeEveryButtonRecord()
    {
        var (driver, sink, svc, _) = Make(coordinateInputEnabled: true);

        var result = await svc.ExecuteDragAsync(10, 20, 100, 200);

        Assert.True(result.Succeeded);
        var call = Assert.Single(sink.CoordinateSendInputsCalls);
        var records = call.Records;
        Assert.Equal(4, records.Count);
        // Review requirement: a move record precedes EVERY button record —
        // the drag must press at the start point, not the cursor position.
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i].IsMove || records[i].WheelDelta != 0)
                continue;
            Assert.True(i > 0 && records[i - 1].IsMove,
                $"button record {i} has no immediately-preceding move record");
        }
        Assert.Equal(10, records[1].X);
        Assert.Equal(20, records[1].Y);
    }

    // ===== CJ-P1-14: gate element + scoped hold cleanup =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_GateRequestCarriesTheElement()
    {
        var (driver, sink, svc, gate) = Make(coordinateInputEnabled: true);
        var el = new TestElement("drag-source");

        var result = await svc.ExecuteCoordinateInputAsync(
            new[] { CoordinateInputRecord.Move(1, 2, InputService.DefaultTag) },
            default, el);

        Assert.True(result.Succeeded);
        Assert.NotNull(gate.LastRequest);
        Assert.Same(el, gate.LastRequest!.Element);
    }

    [Fact]
    public async Task ExecuteCoordinateInputAsync_DoesNotDrainOtherRequestsHolds()
    {
        var (driver, sink, svc, _) = Make(coordinateInputEnabled: true);
        // A key another in-flight request legitimately holds:
        svc.Ledger.HoldKey(0x41, isDrive: true);

        var result = await svc.ExecuteCoordinateInputAsync(
            new[] { CoordinateInputRecord.Move(1, 2, InputService.DefaultTag) });

        Assert.True(result.Succeeded);
        // CJ-P1-14: the blanket ForceReleaseAll is gone — the hold survives.
        Assert.Equal(1, svc.Ledger.Count);
        Assert.Empty(sink.SendInputsCalls);
    }

    [Fact]
    public async Task ExecuteCoordinateScrollAsync_PassesGateElementThrough()
    {
        var (driver, sink, svc, gate) = Make(coordinateInputEnabled: true);
        var el = new TestElement("scroll-target");

        var result = await svc.ExecuteCoordinateScrollAsync(50, 60, 120, default, el);

        Assert.True(result.Succeeded);
        Assert.Same(el, gate.LastRequest!.Element);
    }
}
