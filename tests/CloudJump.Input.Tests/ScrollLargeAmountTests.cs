using System;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Input.Tests;

/// <summary>CJ-P2-2R regression coverage: scroll amounts &gt; 6 must scroll
/// RELATIVELY (decomposed into repeated relative Scroll() calls), never via
/// the legacy percent fallback — which was an ABSOLUTE jump (amount*5 percent)
/// and reset the axis NOT being scrolled to 0. Amounts 1-6 keep their
/// single-call increment path (CJ-P2-2 primary fix, not retested here).</summary>
public class ScrollLargeAmountTests
{
    private static (FakeUIAPatternDriver driver, FakeInputSink sink, InputService svc) Make()
    {
        var driver = new FakeUIAPatternDriver();
        var sink = new FakeInputSink();
        var gate = new VetoNeverGate();
        var svc = new InputService(driver, sink, gate, pacer: _ => Task.CompletedTask);
        return (driver, sink, svc);
    }

    private sealed class VetoNeverGate : IActionGate
    {
        public GateDecision Decide(InputRequest request) => GateDecision.Allow();
    }

    private sealed class TestElement : IUIElement
    {
        public TestElement(object handle) => NativeHandle = handle;
        public object NativeHandle { get; }
    }

    // ===== Decomposition mapping (pure logic — the relative-step plan) =====

    [Theory]
    [InlineData(7, 2, 1)]
    [InlineData(8, 2, 2)]
    [InlineData(9, 3, 0)]
    [InlineData(10, 3, 1)]
    [InlineData(11, 3, 2)]
    [InlineData(12, 4, 0)]
    [InlineData(13, 4, 1)]
    [InlineData(14, 4, 2)]
    [InlineData(15, 5, 0)]
    [InlineData(16, 5, 1)]
    [InlineData(17, 5, 2)]
    [InlineData(18, 6, 0)]
    [InlineData(19, 6, 1)]
    [InlineData(20, 6, 2)]
    public void DecomposeScrollSteps_MapsAmounts7To20(int amount, int expectedLarge, int expectedSmall)
    {
        var (large, small) = RealUIAPatternDriver.DecomposeScrollSteps(amount);
        Assert.Equal(expectedLarge, large);
        Assert.Equal(expectedSmall, small);
        // Conservation: large*3 + small == amount (Large ~= 3 Small, matching
        // the 1-6 mapping where 4-6 = one Large).
        Assert.Equal(amount, large * 3 + small);
        // Bounded call count: at most 6 Large + 2 Small = 8 relative calls.
        Assert.True(large + small <= 8);
    }

    [Fact]
    public void DecomposeScrollSteps_CoversEveryPinnedAmount7To20()
    {
        for (int amount = 7; amount <= 20; amount++)
        {
            var (large, small) = RealUIAPatternDriver.DecomposeScrollSteps(amount);
            Assert.True(large >= 1);
            Assert.InRange(small, 0, 2);
            Assert.Equal(amount, large * 3 + small);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(-1)]
    [InlineData(21)]
    public void DecomposeScrollSteps_RejectsOutOfRangeAmounts(int amount)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RealUIAPatternDriver.DecomposeScrollSteps(amount));
    }

    // ===== Fake-pattern path: amounts > 6 execute through the pattern path =====

    [Theory]
    [InlineData(ScrollDirection.Down, 7)]
    [InlineData(ScrollDirection.Up, 10)]
    [InlineData(ScrollDirection.Left, 12)]
    [InlineData(ScrollDirection.Right, 20)]
    public async Task Background_Scroll_AmountOver6_UsesPatternPath_RelativeNoFallback(
        ScrollDirection direction, int amount)
    {
        var (driver, sink, svc) = Make();
        var el = new TestElement("scroll-big");
        driver.Support(el, PatternKind.Scroll);

        var req = new InputRequest
        {
            Kind = InputActionKind.Scroll,
            Mode = InputMode.Background,
            Element = el,
            ScrollDirection = direction,
            ScrollAmount = amount,
            TargetWindow = new IntPtr(0x42),
        };

        var result = await svc.ExecuteAsync(req);

        // The relative decomposition lives in RealUIAPatternDriver; at the
        // service level the fake pins that amounts > 6 still dispatch through
        // the pattern path (the old code only reached the percent fallback
        // INSIDE the real driver, so this guards the dispatch contract).
        Assert.True(result.Succeeded);
        Assert.Equal(InputPathUsed.Pattern, result.Path);
        Assert.Equal(1, driver.ScrollCount);
        Assert.Contains((direction, amount), driver.ScrollCalls);
        // No SendInput / raw fallback was fired.
        Assert.Empty(sink.AllSentRecords);
    }
}
