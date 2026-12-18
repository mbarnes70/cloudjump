using CloudJump.Brain;
using Xunit;

namespace CloudJump.Brain.Tests;

public sealed class ProviderStringTests
{
    [Theory]
    [InlineData("openai-compatible:http://localhost:1234", "openai-compatible", "http://localhost:1234")]
    [InlineData("openai-compatible:qwen4", "openai-compatible", "qwen4")]
    [InlineData("fake:test-model", "fake", "test-model")]
    [InlineData("FAKE:MODEL", "FAKE", "MODEL")]
    public void Parse_ValidProviderStrings_ReturnsParsedParts(string input, string expectedVendor, string expectedModel)
    {
        var result = ProviderString.Parse(input);

        Assert.Equal(expectedVendor, result.Vendor);
        Assert.Equal(expectedModel, result.Model);
    }

    [Theory]
    [InlineData("openai-compatible:http://localhost:1234", true, false)]
    [InlineData("fake:test-model", false, true)]
    public void Parse_IsOpenAICompatibleAndIsFake_WorksCorrectly(string input, bool expectedOpenAI, bool expectedFake)
    {
        var result = ProviderString.Parse(input);

        Assert.Equal(expectedOpenAI, result.IsOpenAICompatible);
        Assert.Equal(expectedFake, result.IsFake);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Parse_NullOrWhitespace_ThrowsFormatException(string? input)
    {
        Assert.Throws<FormatException>(() => ProviderString.Parse(input!));
    }

    [Theory]
    [InlineData("no-colon")]
    [InlineData(":model-only")]
    [InlineData("vendor-only:")]
    public void Parse_InvalidFormat_ThrowsFormatException(string input)
    {
        Assert.Throws<FormatException>(() => ProviderString.Parse(input));
    }
}
