using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Input;
using CloudJump.Core.Settings;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Input.Tests;

/// <summary>
/// Tests for the coordinate-input foundation (P1-P4, P7, P8, P10):
/// - CoordinateInputRecord struct and factory methods
/// - FakeInputSink v2 call recording parity
/// - ExecuteCoordinateInputAsync gated entry with all gates
/// - ExecuteCoordinateScrollAsync / ExecuteDragAsync convenience builders
/// - Coordinate normalization bounds
/// - Amount/coordinate validation
/// </summary>
public class CoordinateInputTests
{
    // ===== Helpers =====

    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc, PassGate gate) Make(
        bool coordinateInputEnabled = false,
        Func<int, Task>? pacer = null)
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new PassGate();
        var svc = new InputService(driver, sink, gate, pacer: pacer ?? (_ => Task.CompletedTask))
        {
            CoordinateInputEnabled = coordinateInputEnabled
        };
        return (driver, sink, svc, gate);
    }

    private sealed class PassGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Allow();
    }

    private sealed class VetoGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Veto("test veto");
    }

    // ===== 1. CoordinateInputRecord factory methods =====

    [Fact]
    public void CoordinateInputRecord_Move_CreatesCorrectRecord()
    {
        var rec = CoordinateInputRecord.Move(100, 200, 0xDEADBEEF);

        Assert.Equal(100, rec.X);
        Assert.Equal(200, rec.Y);
        Assert.Equal(CoordinateInputRecord.MouseEventFlags.Move | CoordinateInputRecord.MouseEventFlags.Absolute | CoordinateInputRecord.MouseEventFlags.VirtualDesk, rec.Flags);
        Assert.Equal(0u, rec.Data);
        Assert.Equal(0xDEADBEEF, rec.ExtraInfo);
    }

    [Fact]
    public void CoordinateInputRecord_LeftDown_CreatesCorrectRecord()
    {
        var rec = CoordinateInputRecord.LeftDown(100, 200, 0xDEADBEEF);

        Assert.Equal(100, rec.X);
        Assert.Equal(200, rec.Y);
        Assert.Equal(CoordinateInputRecord.MouseEventFlags.LeftDown | CoordinateInputRecord.MouseEventFlags.Absolute | CoordinateInputRecord.MouseEventFlags.VirtualDesk, rec.Flags);
        Assert.Equal(0u, rec.Data);
        Assert.Equal(0xDEADBEEF, rec.ExtraInfo);
    }

    [Fact]
    public void CoordinateInputRecord_LeftUp_CreatesCorrectRecord()
    {
        var rec = CoordinateInputRecord.LeftUp(100, 200, 0xDEADBEEF);

        Assert.Equal(CoordinateInputRecord.MouseEventFlags.LeftUp | CoordinateInputRecord.MouseEventFlags.Absolute | CoordinateInputRecord.MouseEventFlags.VirtualDesk, rec.Flags);
    }

    [Fact]
    public void CoordinateInputRecord_Wheel_CreatesCorrectRecord()
    {
        var rec = CoordinateInputRecord.Wheel(100, 200, 120, 0xDEADBEEF);

        Assert.Equal(100, rec.X);
        Assert.Equal(200, rec.Y);
        Assert.Equal(CoordinateInputRecord.MouseEventFlags.Wheel | CoordinateInputRecord.MouseEventFlags.Absolute | CoordinateInputRecord.MouseEventFlags.VirtualDesk, rec.Flags);
        Assert.Equal(120u, rec.Data);
        Assert.Equal(0xDEADBEEF, rec.ExtraInfo);
    }

    [Fact]
    public void CoordinateInputRecord_AllKinds_CarryAbsoluteAndVirtualDeskFlags()
    {
        // Coordinates are normalized against VIRTUAL-DESKTOP metrics (SM_*VIRTUALSCREEN),
        // so every record must carry MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK —
        // otherwise SendInput maps them into primary-monitor space and multi-monitor
        // coordinates land at the wrong position (proposal §2.1-§2.3).
        var records = new[]
        {
            CoordinateInputRecord.Move(10, 20),
            CoordinateInputRecord.LeftDown(10, 20),
            CoordinateInputRecord.LeftUp(10, 20),
            CoordinateInputRecord.RightDown(10, 20),
            CoordinateInputRecord.RightUp(10, 20),
            CoordinateInputRecord.MiddleDown(10, 20),
            CoordinateInputRecord.MiddleUp(10, 20),
            CoordinateInputRecord.Wheel(10, 20, 120),
            CoordinateInputRecord.HWheel(10, 20, -120),
        };

        foreach (var rec in records)
        {
            Assert.True((rec.Flags & CoordinateInputRecord.MouseEventFlags.Absolute) != 0,
                $"missing MOUSEEVENTF_ABSOLUTE: {rec}");
            Assert.True((rec.Flags & CoordinateInputRecord.MouseEventFlags.VirtualDesk) != 0,
                $"missing MOUSEEVENTF_VIRTUALDESK: {rec}");
        }
    }

    // ===== 2. FakeInputSink v2 call recording =====

    [Fact]
    public void FakeInputSink_SendInputs_Coordinate_RecordsCall()
    {
        var sink = new FakeInputSink();
        var record1 = CoordinateInputRecord.Move(100, 200, 0x123);
        var record2 = CoordinateInputRecord.Wheel(100, 200, 120, 0x123);
        var records = new List<CoordinateInputRecord> { record1, record2 };

        var result = sink.SendInputs(records, 0x434A0002);

        Assert.True(result.AllSent);
        Assert.Single(sink.CoordinateSendInputsCalls);
        var coordinateCall = sink.CoordinateSendInputsCalls[0];
        Assert.Equal(2, coordinateCall.TotalRecords);
        Assert.Equal(0x434A0002u, coordinateCall.DExtraInfo);
    }

    [Fact]
    public void FakeInputSink_SendInputs_Coordinate_Empty_ReturnsEmptyResult()
    {
        var sink = new FakeInputSink();
        var result = sink.SendInputs(Array.Empty<CoordinateInputRecord>(), 0x123);

        Assert.Equal(0, result.Sent);
        Assert.Equal(0, result.Requested);
        Assert.Single(sink.CoordinateSendInputsCalls);
        Assert.True(sink.CoordinateSendInputsCalls[0].WasEmpty);
    }

    [Fact]
    public void FakeInputSink_SendInputs_Coordinate_RespectsSendInputSucceeds()
    {
        var sink = new FakeInputSink { SendInputSucceeds = false };
        var record = CoordinateInputRecord.Move(1, 2, 1);
        var records = new[] { record };

        var result = sink.SendInputs(records, 1);

        Assert.False(result.AllSent);
        Assert.Equal(0, result.Sent);
        Assert.Equal(1, result.Requested);
    }

    [Fact]
    public void FakeInputSink_LegacySendInputs_Unchanged()
    {
        var sink = new FakeInputSink();
        var records = new[]
        {
            new SyntheticInputRecord { IsDown = true, IsMouse = 0, Vk = 0x41 },
            new SyntheticInputRecord { IsDown = false, IsMouse = 0, Vk = 0x41 },
        };

        var result = sink.SendInputs(records, 0x123);

        Assert.True(result.AllSent);
        Assert.Single(sink.SendInputsCalls);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    // ===== 3. Gated entry: CoordinateInputEnabled kill-switch =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_Disabled_ReturnsInvalidArgument()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: false);
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("CoordinateInputEnabled is false", result.Detail);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    [Fact]
    public async Task ExecuteCoordinateInputAsync_Enabled_Proceeds()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.True(result.Succeeded);
        Assert.Single(sink.CoordinateSendInputsCalls);
    }

    // ===== 4. Gated entry: Safety gate veto =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_SafetyVeto_ReturnsVetoed()
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new VetoGate();
        var svc = new InputService(driver, sink, gate, pacer: _ => Task.CompletedTask)
        {
            CoordinateInputEnabled = true
        };
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, result.FailReason);
        Assert.Contains("test veto", result.Detail);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    // ===== 4b. Gated entry: IsStopped global veto =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_IsStopped_ReturnsVetoed()
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var safety = new SafetyService(new SafetyConfig { DriveOptIn = true }, initialMode: SessionMode.Drive);
        safety.Stop(StopReason.UserCancel);

        var svc = new InputService(driver, sink, safety, pacer: _ => Task.CompletedTask)
        {
            CoordinateInputEnabled = true
        };
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, result.FailReason);
        Assert.Contains("stopped", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    // ===== 5. Gated entry: Elevation check =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_ElevatedWindow_ReturnsElevatedTarget()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);
        sink.ElevatedWindow = true;
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.ElevatedTarget, result.FailReason);
        Assert.Contains("elevated", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    // ===== 6. Gated entry: Window ownership check =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_OwnershipMismatch_ReturnsForegroundMismatch()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);
        sink.OwnershipVerified = false;
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.ForegroundMismatch, result.FailReason);
        Assert.Contains("does not own", result.Detail);
        Assert.Empty(sink.CoordinateSendInputsCalls);
    }

    // ===== 7. Gated entry: Null/empty records =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_NullRecords_ReturnsInvalidArgument()
    {
        var (_, _, svc, _) = Make(coordinateInputEnabled: true);

        var result = await svc.ExecuteCoordinateInputAsync(null!);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("null or empty", result.Detail);
    }

    [Fact]
    public async Task ExecuteCoordinateInputAsync_EmptyRecords_ReturnsInvalidArgument()
    {
        var (_, _, svc, _) = Make(coordinateInputEnabled: true);

        var result = await svc.ExecuteCoordinateInputAsync(Array.Empty<CoordinateInputRecord>());

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("null or empty", result.Detail);
    }

    // ===== 8. Gated entry: Coordinate validation =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_CoordinatesOutOfRange_ReturnsInvalidArgument()
    {
        var (_, _, svc, _) = Make(coordinateInputEnabled: true);
        // X = -32769 is below signed pixel lower bound (-32768..65535)
        var records = new[] { new CoordinateInputRecord(X: -32769, Y: 200) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("out of range", result.Detail);
    }

    [Fact]
    public async Task ExecuteCoordinateInputAsync_CoordinatesTooLarge_ReturnsInvalidArgument()
    {
        var (_, _, svc, _) = Make(coordinateInputEnabled: true);
        var records = new[] { new CoordinateInputRecord(X: 70000, Y: 200) }; // X > 65535

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("out of range", result.Detail);
    }

    [Fact]
    public async Task ExecuteCoordinateInputAsync_ValidCoordinates_Passes()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);
        var records = new[]
        {
            CoordinateInputRecord.Move(0, 0, 0x123),
            CoordinateInputRecord.Move(65535, 65535, 0x123),
        };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.True(result.Succeeded);
        Assert.Equal(2, sink.CoordinateSendInputsCalls[0].Records.Count);
    }

    // ===== 8b. Negative coordinates (virtual desktop) accepted =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_NegativeCoordsWithinVirtualDesktop_Accepted()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);
        // Monitors to the left/above the primary report negative physical pixels
        // (e.g. X = -960 on a 2560-wide secondary left of the primary)
        var records = new[]
        {
            CoordinateInputRecord.Move(-960, -1080, 0x123),      // realistic negative
            CoordinateInputRecord.Move(-32768, -32768, 0x123),  // signed lower bound
        };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.True(result.Succeeded);
        var sent = sink.CoordinateSendInputsCalls[0].Records;
        Assert.Equal(-960, sent[0].X);
        Assert.Equal(-32768, sent[1].X);
    }

    [Fact]
    public async Task ExecuteCoordinateInputAsync_YAboveUpperBound_ReturnsInvalidArgument()
    {
        var (_, _, svc, _) = Make(coordinateInputEnabled: true);
        var records = new[] { new CoordinateInputRecord(X: 100, Y: 65536) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("out of range", result.Detail);
    }

    // ===== 2b. HWheel flag tests =====

    [Fact]
    public void CoordinateInputRecord_HWheel_MapsToHWheelFlag()
    {
        var rec = CoordinateInputRecord.HWheel(100, 200, 120, 0xDEADBEEF);

        Assert.Equal(100, rec.X);
        Assert.Equal(200, rec.Y);
        uint expectedFlags = CoordinateInputRecord.MouseEventFlags.HWheel |
                             CoordinateInputRecord.MouseEventFlags.Absolute |
                             CoordinateInputRecord.MouseEventFlags.VirtualDesk;
        Assert.Equal(expectedFlags, rec.Flags);
        Assert.Equal(120u, rec.Data);
        Assert.Equal(0xDEADBEEF, rec.ExtraInfo);
        Assert.True(rec.IsHWheel);
    }

    [Fact]
    public void CoordinateInputRecord_NegativeHWheelDelta_DataWrapsAsUint()
    {
        var rec = CoordinateInputRecord.HWheel(10, 20, -120);
        // (uint)-120 wraps as expected for the mouseData field
        Assert.Equal(unchecked((uint)(-120)), rec.Data);
        uint expectedFlags = CoordinateInputRecord.MouseEventFlags.HWheel |
                             CoordinateInputRecord.MouseEventFlags.Absolute |
                             CoordinateInputRecord.MouseEventFlags.VirtualDesk;
        Assert.Equal(expectedFlags, rec.Flags);
    }

    [Fact]
    public void CoordinateInputRecord_VerticalWheel_KeepsVerticalWheelFlag_NotHWheel()
    {
        var rec = CoordinateInputRecord.Wheel(100, 200, -120);
        uint flags = rec.Flags;
        Assert.True((flags & CoordinateInputRecord.MouseEventFlags.Wheel) != 0,
            "vertical wheel must keep MOUSEEVENTF_WHEEL");
        Assert.True((flags & CoordinateInputRecord.MouseEventFlags.HWheel) == 0,
            "vertical wheel must NOT carry MOUSEEVENTF_HWHEEL");
        Assert.Equal(unchecked((uint)(-120)), rec.Data);
    }

    [Fact]
    public void CoordinateInputRecord_HWheel_IsHWheelPropertyTrue()
    {
        var hWheelRec = CoordinateInputRecord.HWheel(50, 60, 30);
        Assert.True(hWheelRec.IsHWheel);

        var wheelRec = CoordinateInputRecord.Wheel(50, 60, 30);
        Assert.False(wheelRec.IsHWheel);
    }

    // ===== 9. ExecuteCoordinateScrollAsync =====

    [Fact]
    public async Task ExecuteCoordinateScrollAsync_Enabled_SendsMoveAndWheel()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);

        var result = await svc.ExecuteCoordinateScrollAsync(100, 200, 120);

        Assert.True(result.Succeeded);
        var call = Assert.Single(sink.CoordinateSendInputsCalls);
        Assert.Equal(2, call.Records.Count);
    }

    // ===== 10. ExecuteDragAsync =====

    [Fact]
    public async Task ExecuteDragAsync_Enabled_SendsDragSequence()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);

        var result = await svc.ExecuteDragAsync(10, 20, 100, 200);

        Assert.True(result.Succeeded);
        var call = Assert.Single(sink.CoordinateSendInputsCalls);
        Assert.Equal(4, call.Records.Count);
    }

    // ===== 11. Cancellation token honored =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_CancellationToken_Throws()
    {
        var (_, _, svc, _) = Make(coordinateInputEnabled: true);
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };
        var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.ExecuteCoordinateInputAsync(records, cts.Token));
    }

    // ===== 12. SendInput truncated handling =====

    [Fact]
    public async Task ExecuteCoordinateInputAsync_SendInputTruncated_ReturnsFail()
    {
        var (_, sink, svc, _) = Make(coordinateInputEnabled: true);
        sink.SendInputSucceeds = false;
        var records = new[] { CoordinateInputRecord.Move(100, 200, 0x123) };

        var result = await svc.ExecuteCoordinateInputAsync(records);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.SendInputTruncated, result.FailReason);
        Assert.Contains("accepted 0/1", result.Detail);
    }
}