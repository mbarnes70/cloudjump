using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Input.Tests;

/// <summary>
/// CJ-P1-3 remainder: DoubleClick / RightClick execution and modifier-chord
/// PressKey (Ctrl→Shift→Alt→Win down order, reverse up order, guard interplay).
/// </summary>
public class InstantClicksAndChordsTests
{
    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc, InstantClicksAndChordsGate gate) Make(
        Func<int, Task>? pacer = null)
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new InstantClicksAndChordsGate();
        var svc = new InputService(driver, sink, gate, pacer: pacer ?? (_ => Task.CompletedTask));
        return (driver, sink, svc, gate);
    }

    private static IUIElement El(FakeUIAPatternDriver driver, object handle, int x = 100, int y = 100)
    {
        driver.ElementCenters[handle] = new Point(x, y);
        return new TestElement(handle);
    }

    // ===== Background DoubleClick / RightClick =====

    [Fact]
    public async Task Background_DoubleClick_PostsTwoLeftClicks_WithOnePaceBetween()
    {
        var pacedMs = new List<int>();
        var (driver, sink, svc, _) = Make(pacer: ms => { pacedMs.Add(ms); return Task.CompletedTask; });
        var el = El(driver, "btn-dbl");

        var req = new InputRequest
        {
            Kind = InputActionKind.DoubleClick,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.RawPost, result.Path);
        Assert.Equal(2, sink.PostedScreenClicks.Count);
        Assert.All(sink.PostedScreenClicks, c =>
        {
            Assert.Equal(MouseButton.Left, c.Button);
            Assert.Equal(new IntPtr(0x42), c.TargetWindow);
            Assert.Equal(100, c.ScreenX);
            Assert.Equal(100, c.ScreenY);
        });
        Assert.Single(pacedMs); // one wait between the two clicks (within the double-click threshold)
        Assert.Equal(InputService.DefaultCharPaceMs, pacedMs[0]);
    }

    [Fact]
    public async Task Background_RightClick_PostsOneRightClick()
    {
        var (driver, sink, svc, _) = Make();
        var el = El(driver, "btn-right");

        var req = new InputRequest
        {
            Kind = InputActionKind.RightClick,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.RawPost, result.Path);
        Assert.Single(sink.PostedScreenClicks);
        Assert.Equal(MouseButton.Right, sink.PostedScreenClicks[0].Button);
    }

    [Fact]
    public async Task Background_DoubleClick_RequiresElement()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.DoubleClick,
            Mode = InputMode.Background,
            Element = null,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Empty(sink.PostedScreenClicks);
    }

    [Fact]
    public async Task Background_RightClick_Refused_WhenOwnershipFails()
    {
        var (driver, sink, svc, _) = Make();
        sink.OwnershipVerified = false;
        var el = El(driver, "btn-right-owned");

        var req = new InputRequest
        {
            Kind = InputActionKind.RightClick,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.OwnershipCheckFailed, result.FailReason);
        Assert.Empty(sink.PostedScreenClicks);
    }

    // ===== Drive DoubleClick / RightClick =====

    [Fact]
    public async Task Drive_DoubleClick_SendsTwoFullClickBatches_Tagged()
    {
        var (driver, sink, svc, _) = Make();
        var el = El(driver, "btn-dbl-drive");

        var req = new InputRequest
        {
            Kind = InputActionKind.DoubleClick,
            Mode = InputMode.Drive,
            Element = el,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.SendInput, result.Path);
        Assert.Equal(2, sink.CoordinateSendInputsCalls.Count); // two full move+down+up batches
        foreach (var call in sink.CoordinateSendInputsCalls)
        {
            Assert.Equal(3, call.TotalRecords); // Move, LeftDown, LeftUp
            Assert.Equal(InputService.DefaultTag, call.DExtraInfo);
            Assert.Equal(MouseButton.Left, call.Records[1].Button);
            Assert.Equal(MouseButton.Left, call.Records[2].Button);
            Assert.True(call.Records[1].IsDown);
            Assert.False(call.Records[2].IsDown);
        }
    }

    [Fact]
    public async Task Drive_DoubleClick_FailsCleanly_WhenSecondClickFails()
    {
        // The sink starts succeeding; the pacer that fires BETWEEN the two
        // clicks flips it off, so the first click is sent and the second is
        // truncated — the second click must report honestly.
        FakeInputSink? sinkRef = null;
        var (driver, sink, svc, _) = Make(pacer: _ =>
        {
            sinkRef!.SendInputSucceeds = false;
            return Task.CompletedTask;
        });
        sinkRef = sink;
        var el = El(driver, "btn-dbl-fail");

        var req = new InputRequest
        {
            Kind = InputActionKind.DoubleClick,
            Mode = InputMode.Drive,
            Element = el,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.SendInputTruncated, result.FailReason);
        Assert.Equal(2, sink.CoordinateSendInputsCalls.Count); // first batch sent, second truncated
    }

    [Fact]
    public async Task Drive_RightClick_SendsRightButtonBatch_Tagged()
    {
        var (driver, sink, svc, _) = Make();
        var el = El(driver, "btn-right-drive");

        var req = new InputRequest
        {
            Kind = InputActionKind.RightClick,
            Mode = InputMode.Drive,
            Element = el,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.SendInput, result.Path);
        Assert.Single(sink.CoordinateSendInputsCalls);
        var call = sink.CoordinateSendInputsCalls[0];
        Assert.Equal(3, call.TotalRecords); // Move, RightDown, RightUp
        Assert.Equal(InputService.DefaultTag, call.DExtraInfo);
        Assert.Equal(MouseButton.Right, call.Records[1].Button);
        Assert.Equal(MouseButton.Right, call.Records[2].Button);
        Assert.True(call.Records[1].IsDown);
        Assert.False(call.Records[2].IsDown);
    }

    // ===== Drive modifier chords =====

    [Fact]
    public async Task Drive_Chord_DownOrderModifiersFirst_UpOrderReversed_EveryRecordTagged()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x54, // 'T'
            Modifiers = KeyModifiers.Ctrl | KeyModifiers.Alt, // ctrl+alt+T-style chord
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.SendInput, result.Path);
        Assert.Equal(2, sink.SendInputsCalls.Count); // down batch, up batch
        Assert.All(sink.SendInputsCalls, c => Assert.Equal(InputService.DefaultTag, c.DExtraInfo));

        // Down batch: Ctrl down, Alt down, 'T' down.
        var down = sink.SendInputsCalls[0].Records;
        Assert.Equal(3, down.Count);
        Assert.True(down[0].IsDown && down[0].Vk == 0x11);
        Assert.True(down[1].IsDown && down[1].Vk == 0x12);
        Assert.True(down[2].IsDown && down[2].Vk == 0x54);

        // Up batch: 'T' up first, then REVERSE modifier order (Alt, Ctrl).
        var up = sink.SendInputsCalls[1].Records;
        Assert.Equal(3, up.Count);
        Assert.False(up[0].IsDown);
        Assert.Equal(0x54u, up[0].Vk);
        Assert.False(up[1].IsDown);
        Assert.Equal(0x12u, up[1].Vk);
        Assert.False(up[2].IsDown);
        Assert.Equal(0x11u, up[2].Vk);
    }

    [Fact]
    public async Task Drive_Chord_AllFourModifiers_FullDownUpCycle()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x44, // 'D'
            Modifiers = KeyModifiers.Ctrl | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Win,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        var down = sink.SendInputsCalls[0].Records;
        Assert.Equal(5, down.Count);
        Assert.Equal(new uint[] { 0x11, 0x10, 0x12, 0x5B, 0x44 }, new[]
        {
            down[0].Vk, down[1].Vk, down[2].Vk, down[3].Vk, down[4].Vk,
        });
        var up = sink.SendInputsCalls[1].Records;
        Assert.Equal(new uint[] { 0x44, 0x5B, 0x12, 0x10, 0x11 }, new[]
        {
            up[0].Vk, up[1].Vk, up[2].Vk, up[3].Vk, up[4].Vk,
        });
    }

    [Fact]
    public async Task Drive_Chord_ModifierGuardStillRefuses_BeforeAnyRecordIsSent()
    {
        var (driver, sink, svc, _) = Make();
        sink.ModifiersDown = true; // the USER is holding a guarded modifier

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x54,
            Modifiers = KeyModifiers.Ctrl,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.ModifierGuard, result.FailReason);
        Assert.Empty(sink.SendInputsCalls); // nothing was sent — the guard is NOT bypassed by chords
    }

    [Fact]
    public async Task Drive_ChordHold_LedgerHoldsKeyThenModifiers_ReleaseOrderReversed()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x54, // 'T'
            Modifiers = KeyModifiers.Ctrl | KeyModifiers.Alt,
            Hold = true,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(3, svc.Ledger.Count);
        // Ledger order: key first, then modifiers reversed (Alt, Ctrl) — so
        // ForceReleaseAll releases the key before its modifiers.
        Assert.Equal(0x54u, svc.Ledger.Held[0].Vk);
        Assert.Equal(0x12u, svc.Ledger.Held[1].Vk);
        Assert.Equal(0x11u, svc.Ledger.Held[2].Vk);

        svc.ForceReleaseAll();
        var up = sink.SendInputsCalls[1].Records;
        Assert.Equal(3, up.Count);
        Assert.All(up, r => Assert.False(r.IsDown));
        Assert.Equal(new uint[] { 0x54, 0x12, 0x11 }, new[] { up[0].Vk, up[1].Vk, up[2].Vk });
    }

    [Fact]
    public async Task Drive_Chord_TruncatedDownBatch_ReportsHonestly()
    {
        var (driver, sink, svc, _) = Make();
        sink.SendInputSucceeds = false;

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x54,
            Modifiers = KeyModifiers.Ctrl,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.SendInputTruncated, result.FailReason);
        Assert.Single(sink.SendInputsCalls); // up batch never attempted
    }

    // ===== Background modifier chords =====

    [Fact]
    public async Task Background_Chord_PostsModifiersAroundKeyPair_InReverseUpOrder()
    {
        var (driver, sink, svc, _) = Make();
        var el = El(driver, "anchor");

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Background,
            VirtualKey = 0x54, // 'T'
            Modifiers = KeyModifiers.Ctrl | KeyModifiers.Alt,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.RawPost, result.Path);
        var keys = sink.PostedKeys;
        Assert.Equal(6, keys.Count);
        Assert.True(keys[0].KeyUp == false && keys[0].Vk == 0x11);  // Ctrl down
        Assert.True(keys[1].KeyUp == false && keys[1].Vk == 0x12);  // Alt down
        Assert.True(keys[2].KeyUp == false && keys[2].Vk == 0x54);  // 'T' down
        Assert.True(keys[3].KeyUp && keys[3].Vk == 0x54);           // 'T' up
        Assert.True(keys[4].KeyUp && keys[4].Vk == 0x12);           // Alt up
        Assert.True(keys[5].KeyUp && keys[5].Vk == 0x11);           // Ctrl up
    }

    [Fact]
    public async Task Background_Chord_FailedModifierDown_PostsNothingElse()
    {
        var (driver, sink, svc, _) = Make();
        sink.PostSucceeds = false;
        var el = El(driver, "anchor-fail");

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Background,
            VirtualKey = 0x54,
            Modifiers = KeyModifiers.Ctrl,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.PostFailed, result.FailReason);
        Assert.Contains("modifier key-down", result.Detail!);
    }

    [Fact]
    public async Task Background_Chord_OwnershipCheckStillApplies()
    {
        var (driver, sink, svc, _) = Make();
        sink.OwnershipVerified = false;
        var el = El(driver, "anchor-owned");

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Background,
            VirtualKey = 0x54,
            Modifiers = KeyModifiers.Ctrl,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.OwnershipCheckFailed, result.FailReason);
        Assert.Empty(sink.PostedKeys);
    }

    // ===== Regression: no modifiers = unchanged behavior =====

    [Fact]
    public async Task Background_PressKey_WithoutModifiers_Unchanged()
    {
        var (driver, sink, svc, _) = Make();
        var el = El(driver, "anchor-plain");

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Background,
            VirtualKey = 0x0D, // Enter
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(2, sink.PostedKeys.Count); // down + up only, no modifier posts
        Assert.False(sink.PostedKeys[0].KeyUp);
        Assert.True(sink.PostedKeys[1].KeyUp);
    }

    [Fact]
    public async Task Drive_PressKey_WithoutModifiers_Unchanged()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x41,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(2, sink.SendInputsCalls.Count);
        Assert.Single(sink.SendInputsCalls[0].Records);
        Assert.Single(sink.SendInputsCalls[1].Records);
    }

    // ===== Helpers =====

    private sealed class TestElement : IUIElement
    {
        public TestElement(object handle) => NativeHandle = handle;
        public object NativeHandle { get; }
    }

    private sealed class InstantClicksAndChordsGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Allow();
    }
}
