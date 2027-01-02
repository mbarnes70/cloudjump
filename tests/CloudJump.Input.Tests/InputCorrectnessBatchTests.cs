using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using CloudJump.Input;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Input.Tests;

/// <summary>
/// CJ-P2-3 (WM_CHAR background typing), CJ-P3-8 (absolute-coord off-by-one),
/// CJ-P3-9 (keyboard-layout honesty + AltGr), CJ-P3-11 (thread-safe caches)
/// — the input-correctness batch.
/// </summary>
public class InputCorrectnessBatchTests
{
    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc) Make()
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var svc = new InputService(driver, sink, new PassGate(), pacer: _ => Task.CompletedTask);
        return (driver, sink, svc);
    }

    private sealed class PassGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Allow();
    }

    private sealed class TestElement : IUIElement
    {
        public TestElement(object handle) => NativeHandle = handle;
        public object NativeHandle { get; }
    }

    private static IUIElement ElementWithCenter(FakeUIAPatternDriver driver, string handle)
    {
        var el = new TestElement(handle);
        driver.ElementCenters[handle] = new System.Drawing.Point(100, 100);
        return el;
    }

    private static InputRequest BackgroundType(string text) => new()
    {
        Kind = InputActionKind.TypeText,
        Mode = InputMode.Background,
        Text = text,
        Element = null!, // replaced by caller
        TargetWindow = new IntPtr(0x42),
    };

    // ===== CJ-P2-3: WM_CHAR background typing =====

    [Fact]
    public async Task Background_TypeText_UsesWmChar_NoVkShiftSynthesis()
    {
        var (driver, sink, svc) = Make();
        var el = ElementWithCenter(driver, "edit");

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "A!@a",
            Element = el,
            TargetWindow = new IntPtr(0x42),
        });

        Assert.True(result.Succeeded);
        // Exactly one WM_CHAR per character — and critically, NO VK_SHIFT
        // down/up posts around the shifted characters (PostMessage cannot
        // change the target's keyboard state, so those posts typed nothing).
        Assert.Equal(4, sink.PostedChars.Count);
        Assert.Equal(new ushort[] { (ushort)'A', (ushort)'!', (ushort)'@', (ushort)'a' },
            new[] { sink.PostedChars[0].CodeUnit, sink.PostedChars[1].CodeUnit,
                    sink.PostedChars[2].CodeUnit, sink.PostedChars[3].CodeUnit });
        Assert.Empty(sink.PostedKeys);
        Assert.Equal(0, result.SkippedCharacters);
    }

    [Fact]
    public async Task Background_TypeText_SurrogatePair_PostsTwoWmCharMessages()
    {
        var (driver, sink, svc) = Make();
        var el = ElementWithCenter(driver, "edit");

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "\U0001D11E", // U+1D11E musical G clef — one surrogate pair
            Element = el,
            TargetWindow = new IntPtr(0x42),
        });

        Assert.True(result.Succeeded);
        Assert.Equal(2, sink.PostedChars.Count); // one message per UTF-16 unit
        Assert.Equal(0xD834, sink.PostedChars[0].CodeUnit);  // high surrogate
        Assert.Equal(0xDD1E, sink.PostedChars[1].CodeUnit);  // low surrogate
        Assert.Equal(0, result.SkippedCharacters);
    }

    [Fact]
    public async Task Background_TypeText_NonTextControlChar_UsesKeyPath()
    {
        var (driver, sink, svc) = Make();
        var el = ElementWithCenter(driver, "edit");
        // U+0001 (SOH): a control character with no text meaning → the
        // WM_KEYDOWN/UP path with a scan-code lParam.
        sink.ScanOverrides['\u0001'] = new KeyScanResult(0x41); // 'A' key

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "\u0001",
            Element = el,
            TargetWindow = new IntPtr(0x42),
        });

        Assert.True(result.Succeeded);
        Assert.Empty(sink.PostedChars);
        Assert.Equal(2, sink.PostedKeys.Count); // down + up on vk 0x41
        Assert.Equal(0x41u, sink.PostedKeys[0].Vk);
        Assert.False(sink.PostedKeys[0].KeyUp);
        Assert.True(sink.PostedKeys[1].KeyUp);
    }

    [Fact]
    public async Task Background_TypeText_UnmappableControlChar_IsSkipped()
    {
        var (driver, sink, svc) = Make();
        var el = ElementWithCenter(driver, "edit");
        sink.Unmappable.Add('\u0001');

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "\u0001",
            Element = el,
            TargetWindow = new IntPtr(0x42),
        });

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.SkippedCharacters);
        Assert.Empty(sink.PostedChars);
        Assert.Empty(sink.PostedKeys);
    }

    [Fact]
    public async Task Background_TypeText_EnterAndTabGoAsWmChar()
    {
        var (driver, sink, svc) = Make();
        var el = ElementWithCenter(driver, "edit");

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "\r\n\t",
            Element = el,
            TargetWindow = new IntPtr(0x42),
        });

        Assert.True(result.Succeeded);
        // CR/LF/TAB carry text meaning in edit fields → WM_CHAR, not raw VKs.
        Assert.Equal(3, sink.PostedChars.Count);
        Assert.Empty(sink.PostedKeys);
    }

    // ===== CJ-P3-9: layout honesty + AltGr =====

    [Fact]
    public void KeyScanResult_CtrlAltBits_AreSurfaced()
    {
        // VkKeyScanEx bit 2 = Ctrl, bit 3 = Alt (AltGr on European layouts).
        Assert.True(new KeyScanResult(0x631).NeedsCtrlAlt); // e.g. '@' on German layout
        Assert.True(new KeyScanResult(0x431).NeedsCtrlAlt); // Ctrl only
        Assert.True(new KeyScanResult(0x231).NeedsCtrlAlt); // Alt only
        Assert.False(new KeyScanResult(0x131).NeedsCtrlAlt); // Shift only — fine
        Assert.False(new KeyScanResult(0x31).NeedsCtrlAlt);
        // Failure (0xFFFF) trips the mask too, but callers check Success first.
        Assert.True(KeyScanResult.Failure.NeedsCtrlAlt);
    }

    [Fact]
    public async Task Drive_AltGrCharacter_IsSkipped_NotTypeWrongGlyph()
    {
        var (driver, sink, svc) = Make();
        sink.ScanOverrides['@'] = new KeyScanResult(0x631); // needs Ctrl+Alt

        var result = await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Drive,
            Text = "a@b",
        });

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.SkippedCharacters);
        // Only 'a' and 'b' batches were sent.
        Assert.Equal(2, sink.SendInputsCalls.Count);
    }

    [Fact]
    public async Task Background_TypeText_ScanUsesTargetWindowLayout()
    {
        var (driver, sink, svc) = Make();
        var el = ElementWithCenter(driver, "edit");
        sink.ScanOverrides['\u0002'] = new KeyScanResult(0x42);

        await svc.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.TypeText,
            Mode = InputMode.Background,
            Text = "\u0002",
            Element = el,
            TargetWindow = new IntPtr(0x99),
        });

        // CJ-P3-9: control-char mapping must consult the TARGET window's
        // thread layout, not just the calling thread's.
        var call = Assert.Single(sink.ScanKeyForTargetCalls);
        Assert.Equal('\u0002', call.Ch);
        Assert.Equal(new IntPtr(0x99), call.TargetWindow);
    }

    [Fact]
    public void RealInputSink_BuildKeyLParam_EncodesScanCodeAndKeyUp()
    {
        MethodInfo? method = typeof(RealInputSink).GetMethod(
            "BuildKeyLParam", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        IntPtr down = (IntPtr)method!.Invoke(null, new object[] { 0x41u, false })!;
        // repeat count 1, scan code for 'A' (0x1E on US layout) in bits 16-23.
        uint downBits = unchecked((uint)(long)down);
        Assert.Equal(1u, downBits & 0xFFFF);
        uint scan = (downBits >> 16) & 0xFF;
        Assert.True(scan != 0, "scan code must be non-zero (MapVirtualKey)");
        Assert.Equal(0u, downBits & 0x8000_0000);

        IntPtr up = (IntPtr)method.Invoke(null, new object[] { 0x41u, true })!;
        uint upBits = unchecked((uint)(long)up);
        Assert.Equal(0x8000_0000u, upBits & 0x8000_0000u); // KF_UP in the high word
        Assert.Equal(scan, (upBits >> 16) & 0xFF);          // same scan code
        Assert.Equal(1u, upBits & 0xFFFF);                  // repeat count 1
    }

    // ===== CJ-P3-8: absolute-coordinate normalization =====

    [Theory]
    [InlineData(0, 0, 1920, 0)]
    [InlineData(1919, 0, 1920, 65535)] // right-edge pixel maps to EXACTLY 65535
    [InlineData(959, 0, 1920, 32750)] // 959*65535/1919 = 32750 (integer division)
    [InlineData(960, 0, 1920, 32784)] // 960*65535/1919 = 32784 (integer division)
    public void NormalizeToRange_EdgeValues_ArePinned(int coord, int origin, int extent, int expected)
    {
        MethodInfo? method = typeof(RealInputSink).GetMethod(
            "NormalizeToRange", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        int actual = (int)method!.Invoke(null, new object[] { coord, origin, extent })!;
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void NormalizeToRange_DegenerateExtent_ReturnsZero()
    {
        MethodInfo? method = typeof(RealInputSink).GetMethod(
            "NormalizeToRange", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(0, (int)method!.Invoke(null, new object[] { 5, 0, 1 })!);
        Assert.Equal(0, (int)method.Invoke(null, new object[] { 5, 0, 0 })!);
        Assert.Equal(0, (int)method.Invoke(null, new object[] { 5, 0, -3 })!);
    }

    [Fact]
    public void NormalizeToRange_NegativeOrigin_MapsNegativePixelsIntoRange()
    {
        MethodInfo? method = typeof(RealInputSink).GetMethod(
            "NormalizeToRange", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        // Virtual screen: origin -960, extent 1920 → leftmost pixel (-960) = 0,
        // rightmost pixel (959) = 65535.
        Assert.Equal(0, (int)method!.Invoke(null, new object[] { -960, -960, 1920 })!);
        Assert.Equal(65535, (int)method.Invoke(null, new object[] { 959, -960, 1920 })!);
    }

    // ===== CJ-P3-11: thread-safe static caches =====

    [Fact]
    public void RealUIAPatternDriver_CachesAreConcurrentDictionaries()
    {
        // PatternIds
        FieldInfo? patternIds = typeof(RealUIAPatternDriver).GetField(
            "PatternIds", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(patternIds);
        Assert.IsAssignableFrom<System.Collections.Concurrent.ConcurrentDictionary<PatternKind, int>>(
            patternIds!.GetValue(null));

        // FieldHandleField._propCache / _fieldCache
        Type fieldType = typeof(RealUIAPatternDriver).GetNestedType(
            "FieldHandleField", BindingFlags.NonPublic)!;
        FieldInfo? propCache = fieldType.GetField("_propCache", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? fieldCache = fieldType.GetField("_fieldCache", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(propCache);
        Assert.NotNull(fieldCache);
        Assert.IsAssignableFrom<System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo?>>(
            propCache!.GetValue(null));
        Assert.IsAssignableFrom<System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo?>>(
            fieldCache!.GetValue(null));
    }

    [Fact]
    public void RealUIAPatternDriver_PatternIds_BehaviorUnchanged()
    {
        FieldInfo? patternIds = typeof(RealUIAPatternDriver).GetField(
            "PatternIds", BindingFlags.NonPublic | BindingFlags.Static);
        var ids = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<PatternKind, int>>(
            patternIds!.GetValue(null));
        Assert.Equal(6, ids.Count);
        Assert.Equal(10000, ids[PatternKind.Invoke]);
        Assert.Equal(10002, ids[PatternKind.Value]);
        Assert.Equal(10004, ids[PatternKind.Scroll]);
        Assert.Equal(10005, ids[PatternKind.ExpandCollapse]);
        Assert.Equal(10010, ids[PatternKind.SelectionItem]);
        Assert.Equal(10015, ids[PatternKind.Toggle]);
    }
}
