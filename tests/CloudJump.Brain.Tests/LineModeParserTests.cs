using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using Xunit;

namespace CloudJump.Brain.Tests;

public class LineModeParserTests
{
    [Theory]
    [InlineData("click #3", "click", "#3")]
    [InlineData("click #1", "click", "#1")]
    [InlineData("  click #5  ", "click", "#5")]
    public void Parse_Click_ReturnsExpected(string input, string expectedTool, string expectedElement)
    {
        var parsed = LineModeParser.Parse(input);
        Assert.NotNull(parsed);
        var (toolName, _, elementRef) = parsed!.Value;
        Assert.Equal(expectedTool, toolName);
        Assert.Equal(expectedElement, elementRef);
    }

    [Theory]
    [InlineData("Press Ctrl+T", "press", "Ctrl+T")]
    public void Parse_Press_ReturnsExpected(string input, string expectedTool, string expectedKeys)
    {
        var parsed = LineModeParser.Parse(input);
        Assert.NotNull(parsed);
        var (toolName, args, _) = parsed!.Value;
        Assert.Equal(expectedTool, toolName);
        Assert.Equal(expectedKeys, (string)args["keys"]!);
    }

    [Theory]
    [InlineData("wait 500", "wait", 500)]
    public void Parse_Wait_ReturnsExpected(string input, string expectedTool, int expectedMs)
    {
        var parsed = LineModeParser.Parse(input);
        Assert.NotNull(parsed);
        var (toolName, args, _) = parsed!.Value;
        Assert.Equal(expectedTool, toolName);
        Assert.Equal(expectedMs, args["ms"]!.GetValue<int>());
    }

    [Fact]
    public void Parse_Done_ReturnsCorrectArgs()
    {
        var parsed = LineModeParser.Parse("done \"Task completed\" true");
        Assert.NotNull(parsed);
        var (toolName, args, _) = parsed!.Value;
        Assert.Equal("done", toolName);
        Assert.Equal("Task completed", (string)args["summary"]!);
        Assert.True(args["success"]!.GetValue<bool>());
    }

    // ── CR-V2 F7: wait overflow must not throw OverflowException ──

    [Fact]
    public void Parse_WaitLongDigitRun_ClampsToIntMaxInsteadOfThrowing()
    {
        // Pre-F7, int.Parse threw OverflowException on long digit strings, crashing the
        // session with a cryptic error. Post-fix the value clamps to int.MaxValue and the
        // executor's wait-cap validation rejects it cleanly downstream.
        var parsed = LineModeParser.Parse("wait 99999999999999");
        Assert.NotNull(parsed);
        var (toolName, args, _) = parsed!.Value;
        Assert.Equal("wait", toolName);
        Assert.Equal(int.MaxValue, args["ms"]!.GetValue<int>());
    }

    [Fact]
    public void Parse_WaitNormalValue_StillParsesExactly()
    {
        // Regression guard: ordinary wait values are unaffected by the clamp.
        var parsed = LineModeParser.Parse("wait 2500");
        Assert.NotNull(parsed);
        var (toolName, args, _) = parsed!.Value;
        Assert.Equal("wait", toolName);
        Assert.Equal(2500, args["ms"]!.GetValue<int>());
    }
}