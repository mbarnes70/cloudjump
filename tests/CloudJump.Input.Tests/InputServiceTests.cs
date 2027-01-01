using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Input.Tests;

public class InputServiceTests
{
    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc, ActionGate gate) Make(Func<int, Task>? pacer = null)
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new ActionGate();
        var svc = new InputService(driver, sink, gate, pacer: pacer ?? (_ => Task.CompletedTask));
        return (driver, sink, svc, gate);
    }

    private static IUIElement El(object handle, int x = 100, int y = 100)
    {
        var driver = new FakeUIAPatternDriver();
        driver.ElementCenters[handle] = new Point(x, y);
        return new TestElement(handle);
    }

    // ===== 1. Pattern dispatch order =====

    [Fact]
    public async Task Background_Invoke_PrefersPatternOverRawClick()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("btn1");
        driver.Support(el, PatternKind.Invoke);

        var req = new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Single(driver.Calls);
        Assert.Equal(PatternKind.Invoke, driver.Calls[0].Kind);
    }

    [Fact]
    public async Task Background_Invoke_FallsBackToRawClick_WhenPatternMissing()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("btn2");
        // No Invoke support

        var req = new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.RawPost, result.Path);
        // CJ-P1-7: the click goes through the screen-point → child-window →
        // client-coordinates path, not a direct top-level-window post.
        Assert.Single(sink.PostedScreenClicks);
        Assert.Equal(new IntPtr(0x42), sink.PostedScreenClicks[0].TargetWindow);
        Assert.Equal(new Point(100, 100), new Point(sink.PostedScreenClicks[0].ScreenX, sink.PostedScreenClicks[0].ScreenY));
    }

    [Fact]
    public async Task Background_Toggle_PrefersPatternOverSpaceKey()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("chk1");
        driver.Support(el, PatternKind.Toggle);

        var req = new InputRequest
        {
            Kind = InputActionKind.Toggle,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Single(driver.Calls);
        Assert.Equal(PatternKind.Toggle, driver.Calls[0].Kind);
        Assert.Empty(sink.PostedKeys); // no raw key fallback
    }

    [Fact]
    public async Task Background_Select_PrefersPatternOverSpaceKey()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("item1");
        driver.Support(el, PatternKind.SelectionItem);

        var req = new InputRequest
        {
            Kind = InputActionKind.Select,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Single(driver.Calls);
        Assert.Equal(PatternKind.SelectionItem, driver.Calls[0].Kind);
    }

    [Fact]
    public async Task Background_ExpandCollapse_UsesPattern_WhenSupported()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("tree1");
        driver.Support(el, PatternKind.ExpandCollapse);

        var req = new InputRequest
        {
            Kind = InputActionKind.Expand,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Contains(true, driver.ExpandCollapseStates);
    }

    [Fact]
    public async Task Background_SetValue_PrefersPatternOverTyping()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("edit1");
        driver.Support(el, PatternKind.Value);

        var req = new InputRequest
        {
            Kind = InputActionKind.SetValue,
            Mode = InputMode.Background,
            Element = el,
            Text = "hello",
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Contains("hello", driver.SetValueCalls);
        Assert.Empty(sink.AllSentRecords); // no SendInput
    }

    [Fact]
    public async Task Background_Focus_UsesSetFocusPattern()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("win1");

        var req = new InputRequest
        {
            Kind = InputActionKind.Focus,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Equal(1, driver.FocusCount);
    }

    // ===== 2. Drive mode tagging (dwExtraInfo on every record) =====

    [Fact]
    public async Task Drive_TypeText_EveryRecordHasTag()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "AB",
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.SendInput, result.Path);
        Assert.Equal(2, sink.SendInputsCalls.Count); // two calls: "A" then "B" (each paced)
        Assert.All(sink.SendInputsCalls, c => Assert.Equal(InputService.DefaultTag, c.DExtraInfo));
    }

    [Fact]
    public async Task Drive_PressKey_EveryRecordHasTag()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x41, // 'A'
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        // Non-hold press = down call + up call = 2 SendInputs calls
        Assert.Equal(2, sink.SendInputsCalls.Count);
        Assert.All(sink.SendInputsCalls, c => Assert.Equal(InputService.DefaultTag, c.DExtraInfo));
        // First call: key down; second call: key up
        Assert.True(sink.SendInputsCalls[0].Records[0].IsDown);
        Assert.False(sink.SendInputsCalls[1].Records[0].IsDown);
    }

    [Fact]
    public async Task Drive_HoldKey_RecordsInLedger_WithTag()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x10, // Shift
            Hold = true,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(1, svc.Ledger.Count);
        var held = svc.Ledger.Held[0];
        Assert.False(held.IsMouse);
        Assert.Equal((uint)0x10, held.Vk);
        Assert.True(held.IsDrive);
    }

    [Fact]
    public async Task Drive_HoldButton_RecordsInLedger_WithTag()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("btn-hold");

        var req = new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Drive,
            Hold = true,
            Element = el,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(1, svc.Ledger.Count);
        var held = svc.Ledger.Held[0];
        Assert.True(held.IsMouse);
        Assert.Equal(MouseButton.Left, held.Button);
        Assert.True(held.IsDrive);
    }

    // ===== 3. 15 ms pacing =====

    [Fact]
    public async Task Drive_TypeText_PacesBetweenCharacters()
    {
        var pacedMs = new List<int>();
        var (driver, sink, svc, _) = Make(pacer: ms => { pacedMs.Add(ms); return Task.CompletedTask; });

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "ABC", // 3 chars = 2 paces
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(2, pacedMs.Count);
        Assert.All(pacedMs, ms => Assert.Equal(InputService.DefaultCharPaceMs, ms));
    }

    [Fact]
    public async Task Background_TypeText_PacesBetweenCharacters()
    {
        var pacedMs = new List<int>();
        var (driver, sink, svc, _) = Make(pacer: ms => { pacedMs.Add(ms); return Task.CompletedTask; });
        var el = new TestElement("edit");
        driver.ElementCenters["edit"] = new Point(100, 100);
        sink.OwnershipVerified = true;

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "XYZ", // 3 chars = 2 paces
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(2, pacedMs.Count);
        Assert.All(pacedMs, ms => Assert.Equal(InputService.DefaultCharPaceMs, ms));
    }

    // ===== 4. 1,000-char cap =====

    [Fact]
    public async Task Drive_TypeText_RejectsOverLimit()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = new string('a', 1001),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.OverLength, result.FailReason);
        Assert.Contains("1001", result.Detail!);
    }

    [Fact]
    public async Task Background_TypeText_RejectsOverLimit()
    {
        var (driver, sink, svc, _) = Make();
        var el = new TestElement("edit");
        driver.ElementCenters["edit"] = new Point(100, 100);
        sink.OwnershipVerified = true;

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = new string('b', 1001),
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.OverLength, result.FailReason);
    }

    // ===== 5. Modifier guard =====

    [Fact]
    public async Task Drive_Refuses_WhenModifiersDown()
    {
        var (driver, sink, svc, _) = Make();
        sink.ModifiersDown = true;

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "test",
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.ModifierGuard, result.FailReason);
        Assert.Contains("holding", result.Detail!);
    }

    [Fact]
    public async Task Background_Allows_WhenModifiersDown()
    {
        var (driver, sink, svc, _) = Make();
        sink.ModifiersDown = true;
        driver.Support(new TestElement("btn"), PatternKind.Invoke);
        var el = new TestElement("btn");

        var req = new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
    }

    // ===== 6. ForceReleaseAll releases everything =====

    [Fact]
    public void ForceReleaseAll_ReleasesDriveHolds_InSingleBatch()
    {
        var (driver, sink, svc, _) = Make();

        svc.Ledger.HoldKey(0x41, isDrive: true); // 'A' down
        svc.Ledger.HoldButton(MouseButton.Left, isDrive: true); // left down

        svc.ForceReleaseAll();

        Assert.Equal(0, svc.Ledger.Count);
        Assert.Single(sink.SendInputsCalls); // single batch
        Assert.Equal(2, sink.SendInputsCalls[0].Records.Count); // A-up, L-up
        Assert.All(sink.SendInputsCalls[0].Records, r =>
        {
            Assert.False(r.IsDown);
            Assert.Equal(InputService.DefaultTag, sink.SendInputsCalls[0].DExtraInfo);
        });
    }

    [Fact]
    public void ForceReleaseAll_ReleasesBackgroundHolds_ViaPost()
    {
        var (driver, sink, svc, _) = Make();

        var hwnd = new IntPtr(0x123);
        svc.Ledger.HoldKey(0x42, isDrive: false, hwnd); // 'B' down
        svc.Ledger.HoldButton(MouseButton.Right, isDrive: false, hwnd, 10, 20); // right down

        svc.ForceReleaseAll();

        Assert.Equal(0, svc.Ledger.Count);
        Assert.Single(sink.PostedKeys); // B key-up
        Assert.True(sink.PostedKeys[0].KeyUp);
        Assert.Single(sink.PostedMouse); // right mouse up
        Assert.False(sink.PostedMouse[0].IsDown);
        Assert.Equal(MouseButton.Right, sink.PostedMouse[0].Button);
    }

    [Fact]
    public void ForceReleaseAll_Idempotent()
    {
        var (driver, sink, svc, _) = Make();
        svc.Ledger.HoldKey(0x41, isDrive: true);

        svc.ForceReleaseAll();
        var first = sink.SendInputsCalls.Count;

        svc.ForceReleaseAll();
        var second = sink.SendInputsCalls.Count;

        Assert.Equal(first, second);
    }

    // ===== 7. Elevated window detection =====

    [Fact]
    public async Task Background_DetectsElevatedTarget_AndWarns()
    {
        var (driver, sink, svc, _) = Make();
        sink.ElevatedWindow = true;
        driver.Support(new TestElement("btn"), PatternKind.Invoke);
        var el = new TestElement("btn");

        var req = new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = el,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.ElevatedTarget, result.FailReason);
        Assert.Contains("elevated", result.Detail!);
    }

    [Fact]
    public async Task Drive_DetectsElevatedTarget_AndWarns()
    {
        var (driver, sink, svc, _) = Make();
        sink.ElevatedWindow = true;

        var req = new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "test",
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.ElevatedTarget, result.FailReason);
    }

    // ===== 8. Gate veto =====

    [Fact]
    public async Task GateVeto_PreventsAnyInput()
    {
        var (driver, sink, svc, gate) = Make();
        gate.VetoAll = true;

        var req = new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = new TestElement("btn"),
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, result.FailReason);
        Assert.Empty(driver.Calls);
        Assert.Empty(sink.SendInputsCalls);
        Assert.Empty(sink.PostedKeys);
    }

    // ===== 9. Scroll validation =====

    [Fact]
    public async Task Scroll_MissingElement_ReturnsInvalidArgument()
    {
        var (driver, sink, svc, _) = Make();

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = null,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 3,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("Element", result.Detail!);
        Assert.Equal(0, driver.ScrollCount);
    }

    [Fact]
    public async Task Scroll_MissingDirection_ReturnsInvalidArgument()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("edit1");

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = null,
            ScrollAmount = 3,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("ScrollDirection", result.Detail!);
        Assert.Equal(0, driver.ScrollCount);
    }

    [Fact]
    public async Task Scroll_AmountZero_ReturnsInvalidArgument()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("edit1");

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 0,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("1 and 20", result.Detail!);
        Assert.Equal(0, driver.ScrollCount);
    }

    [Fact]
    public async Task Scroll_Amount21_ReturnsInvalidArgument()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("edit1");

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 21,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.InvalidArgument, result.FailReason);
        Assert.Contains("1 and 20", result.Detail!);
        Assert.Equal(0, driver.ScrollCount);
    }

    // ===== 10. Background scroll dispatch =====

    [Fact]
    public async Task Background_Scroll_PrefersPatternOverRawPost()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll1");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 3,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Equal(1, driver.ScrollCount);
        Assert.Contains((ScrollDirection.Down, 3), driver.ScrollCalls);
        Assert.Empty(sink.AllSentRecords); // no SendInput (mouse wheel) fired
    }

    [Fact]
    public async Task Background_Scroll_UpDirection_UsesPattern()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll1");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Up,
            ScrollAmount = 5,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Contains((ScrollDirection.Up, 5), driver.ScrollCalls);
    }

    [Fact]
    public async Task Background_Scroll_LeftDirection_UsesPattern()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll1");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Left,
            ScrollAmount = 2,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Contains((ScrollDirection.Left, 2), driver.ScrollCalls);
    }

    [Fact]
    public async Task Background_Scroll_RightDirection_UsesPattern()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll1");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Right,
            ScrollAmount = 4,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Contains((ScrollDirection.Right, 4), driver.ScrollCalls);
    }

    [Fact]
    public async Task Background_Scroll_Amount1_Accepted()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll5");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 1,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Equal(1, driver.ScrollCount);
        Assert.Contains((ScrollDirection.Down, 1), driver.ScrollCalls);
    }

    [Fact]
    public async Task Background_Scroll_Amount20_Accepted()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll6");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Up,
            ScrollAmount = 20,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Equal(1, driver.ScrollCount);
        Assert.Contains((ScrollDirection.Up, 20), driver.ScrollCalls);
    }

    [Fact]
    public async Task Background_Scroll_FallsBackToUnsupported_WhenPatternMissing()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll2");
        // No Scroll support declared

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 3,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Unsupported, result.FailReason);
        Assert.Contains("ScrollPattern not supported", result.Detail!);
        Assert.Equal(0, driver.ScrollCount);
    }

    [Fact]
    public async Task Background_Scroll_DriverFailure_SurfacesError()
    {
        var (driver, sink, svc, _) = Make();
        driver.MakeCallsFail = true;
        var el = El("scroll3");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 3,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Unsupported, result.FailReason);
        Assert.Contains("Scroll pattern failed", result.Detail!);
        Assert.Equal(1, driver.ScrollCount); // call was attempted
    }

    // ===== 11. Drive mode scroll =====

    [Fact]
    public async Task Drive_Scroll_ReturnsUnsupported_CannotScrollInDriveMode()
    {
        var (driver, sink, svc, _) = Make();
        var el = El("scroll4");

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Drive,
            Element = el,
            ScrollDirection = ScrollDirection.Down,
            ScrollAmount = 3,
        };

        var result = await svc.ExecuteAsync(req);

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Unsupported, result.FailReason);
        Assert.Contains("drive mode cannot scroll", result.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, driver.ScrollCount);
        Assert.Empty(sink.SendInputsCalls);
    }

    // ===== Helpers =====

    private sealed class TestElement : IUIElement
    {
        public TestElement(object handle) => NativeHandle = handle;
        public object NativeHandle { get; }
    }

    private sealed class ActionGate : IActionGate
    {
        public bool VetoAll { get; set; }

        public GateDecision Decide(InputRequest request)
            => VetoAll ? GateDecision.Veto("test veto") : GateDecision.Allow();
    }
}
