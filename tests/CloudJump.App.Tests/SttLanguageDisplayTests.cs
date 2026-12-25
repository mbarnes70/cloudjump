using CloudJump.Core.Settings;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// FB-16c: STT language display mapping (SpelledOut names for the
/// MainWindow dropdown) must map stored ISO codes to display names
/// and round-trip without touching the stored schema.
/// </summary>
public class SttLanguageDisplayTests
{
    [Theory]
    [InlineData("", "Auto-detect")]
    [InlineData("   ", "Auto-detect")]
    [InlineData(null, "Auto-detect")]
    [InlineData("en", "English")]
    [InlineData("EN", "English")]     // case-insensitive
    [InlineData("de", "German")]
    [InlineData("fr", "French")]
    [InlineData("es", "Spanish")]
    [InlineData("it", "Italian")]
    [InlineData("pt", "Portuguese")]
    [InlineData("nl", "Dutch")]
    [InlineData("ru", "Russian")]
    [InlineData("ja", "Japanese")]
    [InlineData("zh", "Chinese")]
    [InlineData("ko", "Korean")]
    public void DisplayNameFor_KnownCodes(string? code, string expected)
        => Assert.Equal(expected, SttLanguageDisplay.DisplayNameFor(code));

    [Fact]
    public void DisplayNameFor_UnknownCode_FallsBackToRawCode()
    {
        // An unrecognized stored code must not be silently dropped.
        Assert.Equal("sw", SttLanguageDisplay.DisplayNameFor("sw"));
        Assert.Equal("sw", SttLanguageDisplay.DisplayNameFor("sw ")); // whitespace trimmed
    }

    [Fact]
    public void Names_ContainsAllDropdownCodes()
    {
        // Every code the MainWindow SttLanguageCombo exposes must have a
        // display mapping (the combo tags mirror this set).
        foreach (var code in new[] { "en", "de", "fr", "es", "it", "pt", "nl", "ru", "ja", "zh", "ko" })
            Assert.True(SttLanguageDisplay.Names.ContainsKey(code), $"missing display name for '{code}'");
    }
}
