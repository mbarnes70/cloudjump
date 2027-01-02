using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Input.Tests;

/// <summary>
/// P2-25: drive-mode pacing + tagged-input tests that fill gaps in
/// InputServiceTests. Everything asserts on the FakeInputSink's recorded
/// sequence and the injected pacer — no wall-clock sleeps.
/// </summary>
public class DrivePacingAndTaggingTests
{
    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc) Make(
        uint? tag = null)
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var svc = new InputService(driver, sink, new PassGate(), tag: tag,
            pacer: _ => Task.CompletedTask);
        return (driver, sink, svc);
    }

    private sealed class PassGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Allow();
    }

    private static InputRequest DriveType(string text) => new()
    {
        Kind = InputActionKind.TypeText,
        Mode = InputMode.Drive,
        Text = text,
    };

    // ===== Pacing: order + interleave of paces vs SendInputs calls =====

    [Fact]
    public async Task Drive_TypeText_PaceFiresBetweenSendCalls_InOrder()
    {
        var (driver, sink, svc) = Make();
        var order = new List<string>();
        var svc2 = new InputService(driver, sink, new PassGate(),
            pacer: ms => { order.Add($"pace:{ms}"); return Task.CompletedTask; });

        var result = await svc2.ExecuteAsync(DriveType("ABC")); // 3 chars = 3 calls, 2 paces

        Assert.True(result.Succeeded);
        Assert.Equal(3, sink.SendInputsCalls.Count);
        Assert.Equal(2, order.Count);
        Assert.All(order, o => Assert.StartsWith("pace:", o));
        Assert.Equal(InputService.DefaultCharPaceMs.ToString(), order[0]["pace:".Length..]);
        Assert.Equal(InputService.DefaultCharPaceMs.ToString(), order[1]["pace:".Length..]);
        // Each pace requested exactly the default 15 ms; telemetry agrees.
        Assert.Equal(2 * InputService.DefaultCharPaceMs, result.ElapsedPacingMs);
    }

    [Fact]
    public async Task Drive_TypeText_LastCharacterIsNotFollowedByAPace()
    {
        var (driver, sink, svc) = Make();
        int paces = 0;
        var svc2 = new InputService(driver, sink, new PassGate(),
            pacer: _ => { paces++; return Task.CompletedTask; });

        var result = await svc2.ExecuteAsync(DriveType("A")); // single char

        Assert.True(result.Succeeded);
        Assert.Single(sink.SendInputsCalls);
        Assert.Equal(0, paces);
        Assert.Equal(0, result.ElapsedPacingMs);
    }

    [Fact]
    public async Task Drive_TypeText_PacesUseTheConfiguredCharPace_NotTheDefault()
    {
        var (driver, sink, svc) = Make();
        var seen = new List<int>();
        var svc2 = new InputService(driver, sink, new PassGate(), charPaceMs: 40,
            pacer: ms => { seen.Add(ms); return Task.CompletedTask; });

        var result = await svc2.ExecuteAsync(DriveType("AB"));

        Assert.True(result.Succeeded);
        Assert.Equal(new[] { 40 }, seen);
        Assert.Equal(40, result.ElapsedPacingMs);
    }

    // ===== Record shape / sequence on the fake sink =====

    [Fact]
    public async Task Drive_TypeText_EmitsDownThenUp_PerCharacter_InOrder()
    {
        var (driver, sink, svc) = Make();

        var result = await svc.ExecuteAsync(DriveType("AB"));

        Assert.True(result.Succeeded);
        Assert.Equal(2, sink.SendInputsCalls.Count);

        var a = sink.SendInputsCalls[0].Records;
        Assert.Equal(2, a.Count);
        Assert.True(a[0].IsDown);
        Assert.False(a[1].IsDown);
        Assert.Equal((uint)'A', a[0].Vk);
        Assert.Equal((uint)'A', a[1].Vk);

        var b = sink.SendInputsCalls[1].Records;
        Assert.Equal(2, b.Count);
        Assert.True(b[0].IsDown);
        Assert.False(b[1].IsDown);
        Assert.Equal((uint)'B', b[0].Vk);
        Assert.Equal((uint)'B', b[1].Vk);
    }

    [Fact]
    public async Task Drive_TypeText_ShiftCharacter_IsWrappedInShiftDownUp()
    {
        var (driver, sink, svc) = Make();
        // '!' → vk 0x31 with the shift bit set (mirrors VkKeyScanEx).
        sink.ScanOverrides['!'] = new KeyScanResult(0x131);

        var result = await svc.ExecuteAsync(DriveType("!"));

        Assert.True(result.Succeeded);
        var batch = Assert.Single(sink.SendInputsCalls).Records;
        Assert.Equal(4, batch.Count);
        Assert.True(batch[0].IsDown);
        Assert.Equal(0x10u, batch[0].Vk);           // shift down
        Assert.True(batch[1].IsDown);
        Assert.Equal(0x31u, batch[1].Vk);           // '1' down
        Assert.False(batch[2].IsDown);
        Assert.Equal(0x31u, batch[2].Vk);           // '1' up
        Assert.False(batch[3].IsDown);
        Assert.Equal(0x10u, batch[3].Vk);           // shift up
    }

    [Fact]
    public async Task Drive_UnmappableCharacter_IsSkipped_NothingSentForIt()
    {
        var (driver, sink, svc) = Make();
        sink.Unmappable.Add('?');

        var result = await svc.ExecuteAsync(DriveType("a?b"));

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.SkippedCharacters);
        Assert.Equal(2, sink.SendInputsCalls.Count); // only 'a' and 'b'
        Assert.All(sink.AllSentRecords, r => Assert.NotEqual((uint)'?', r.Vk));
    }

    [Fact]
    public async Task Drive_Toggle_EmitsSingleDownUpBatch_Tagged()
    {
        var (driver, sink, svc) = Make();

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Toggle,
            Mode = InputMode.Drive,
            Element = new TestElement("chk"),
        });

        Assert.True(result.Succeeded);
        var call = Assert.Single(sink.SendInputsCalls);
        Assert.Equal(2, call.Records.Count);
        Assert.True(call.Records[0].IsDown);
        Assert.False(call.Records[1].IsDown);
        Assert.Equal(0x20u, call.Records[0].Vk); // space
        Assert.Equal(InputService.DefaultTag, call.DExtraInfo);
    }

    // ===== Tagged-input: the tag rides on every record, and is injectable =====

    [Fact]
    public async Task Drive_CustomTag_IsOnEveryRecordOfEveryCall()
    {
        const uint tag = 0xDEAD_BEEF;
        var (driver, sink, svc) = Make(tag: tag);

        await svc.ExecuteAsync(DriveType("AB"));
        await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x41,
        });

        Assert.NotEmpty(sink.SendInputsCalls);
        Assert.All(sink.SendInputsCalls, c => Assert.Equal(tag, c.DExtraInfo));
        Assert.Equal(tag, sink.LastSentDExtraInfo);
    }

    // ===== Background mode never produces tagged SendInput records =====

    [Fact]
    public async Task Background_TypingUsesPosts_NeverTaggedSendInput()
    {
        var (driver, sink, svc) = Make();
        var el = new TestElement("edit");
        driver.ElementCenters["edit"] = new System.Drawing.Point(100, 100);

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "hi",
            Element = el,
            TargetWindow = new IntPtr(0x42),
        });

        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.RawPost, result.Path);
        Assert.Empty(sink.SendInputsCalls);   // no SendInput at all in background mode
        Assert.Empty(sink.AllSentRecords);    // therefore no drive-tagged records
        // CJ-P2-3: text characters go out as WM_CHAR, one per UTF-16 unit.
        Assert.Equal(2, sink.PostedChars.Count);
        Assert.Equal((ushort)'h', sink.PostedChars[0].CodeUnit);
        Assert.Equal((ushort)'i', sink.PostedChars[1].CodeUnit);
        Assert.Empty(sink.PostedKeys);        // no raw VK posts for plain text
    }

    private sealed class TestElement : IUIElement
    {
        public TestElement(object handle) => NativeHandle = handle;
        public object NativeHandle { get; }
    }
}
