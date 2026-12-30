namespace CloudJump.Voice.Tests;

/// <summary>
/// RM-0.2.0: the PttHotkey setting must no longer be decorative — these tests
/// cover the string → <see cref="PttHotkeyCombo"/> parser and the controller's
/// behavior with a non-default combination.
/// </summary>
public class PttHotkeyComboTests
{
    // ---------- parser: valid combos ----------

    [Fact]
    public void Parse_DefaultCombo_CtrlSpace()
    {
        Assert.True(PttHotkeyCombo.TryParse("Ctrl+Space", out var combo, out var error));
        Assert.Null(error);
        Assert.Equal(PttHotkeyCombo.VkSpace, combo.PrimaryVk);
        Assert.True(combo.Ctrl);
        Assert.False(combo.Alt);
        Assert.False(combo.Shift);
        Assert.Equal("Ctrl+Space", combo.Description);
    }

    [Theory]
    [InlineData("ctrl+space")]
    [InlineData("CTRL + space")] // whitespace around tokens is tolerated
    [InlineData("Control+Space")] // "Control" alias for Ctrl
    public void Parse_IsCaseInsensitive_AndWhitespaceTolerant(string text)
    {
        Assert.True(PttHotkeyCombo.TryParse(text, out var combo, out _));
        Assert.Equal(PttHotkeyCombo.VkSpace, combo.PrimaryVk);
        Assert.True(combo.Ctrl);
        Assert.Equal("Ctrl+Space", combo.Description);
    }

    [Fact]
    public void Parse_MultipleModifiers_PreservesAll()
    {
        Assert.True(PttHotkeyCombo.TryParse("Ctrl+Alt+M", out var combo, out _));
        Assert.Equal(0x4Du, combo.PrimaryVk); // 'M'
        Assert.True(combo.Ctrl);
        Assert.True(combo.Alt);
        Assert.False(combo.Shift);
        Assert.Equal("Ctrl+Alt+M", combo.Description);
    }

    [Fact]
    public void Parse_ModifierOrderIrrelevant_CanonicalDescription()
    {
        Assert.True(PttHotkeyCombo.TryParse("Shift+alt+CTRL+M", out var combo, out _));
        Assert.Equal("Ctrl+Alt+Shift+M", combo.Description);
        Assert.True(combo.Ctrl && combo.Alt && combo.Shift);
    }

    [Theory]
    [InlineData("Shift+F5", 0x74u)]
    [InlineData("Alt+Enter", 0x0Du)]
    [InlineData("Ctrl+7", 0x37u)]
    [InlineData("Ctrl+A", 0x41u)]
    public void Parse_SupportsNamedKeys_FunctionKeys_Letters_Digits(string text, uint expectedVk)
    {
        Assert.True(PttHotkeyCombo.TryParse(text, out var combo, out _));
        Assert.Equal(expectedVk, combo.PrimaryVk);
    }

    [Fact]
    public void Default_IsCtrlSpace()
    {
        Assert.Equal(PttHotkeyCombo.VkSpace, PttHotkeyCombo.Default.PrimaryVk);
        Assert.True(PttHotkeyCombo.Default.Ctrl);
        Assert.False(PttHotkeyCombo.Default.Alt);
        Assert.False(PttHotkeyCombo.Default.Shift);
    }

    // ---------- parser: invalid combos (must fail closed) ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_Empty_Fails(string? text)
    {
        Assert.False(PttHotkeyCombo.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("Space")]            // no modifier — would fire on ordinary typing
    [InlineData("M")]
    [InlineData("Ctrl+")]            // dangling separator
    [InlineData("+Space")]           // empty leading token
    [InlineData("Ctrl+Foo")]         // unknown key
    [InlineData("Ctrl+Space+Enter")] // two primary keys
    [InlineData("Ctrl+Ctrl+Space")]  // duplicate modifier
    [InlineData("Ctrl+F13")]         // out of range function key
    [InlineData("Ctrl+Spacebar")]    // misspelled key
    public void Parse_Invalid_FailsWithReason(string text)
    {
        Assert.False(PttHotkeyCombo.TryParse(text, out var combo, out var error));
        Assert.Equal(PttHotkeyCombo.Default, combo); // parser never yields a half-valid combo
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(text.Trim(), error); // error names the offending input
    }

    // ---------- controller with a non-default combo ----------

    [Fact]
    public void Controller_ConfiguredCombo_EngagesOnThatCombo()
    {
        Assert.True(PttHotkeyCombo.TryParse("Alt+M", out var combo, out _));
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source, combo);
        int held = 0, released = 0;
        ptt.Held += () => held++;
        ptt.Released += () => released++;

        // Ctrl+Space (the old hardcoded combo) must NOT engage anymore.
        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        Assert.False(ptt.IsActive);

        // The configured Alt+M engages regardless of press order...
        source.Send(PushToTalkController.VkSpace, down: false);
        source.Send(PushToTalkController.VkControl, down: false);
        source.Send(0x12 /* Alt */, down: true);
        source.Send(0x4D /* M */, down: true);
        Assert.True(ptt.IsActive);
        Assert.Equal(1, held);

        // ...and releasing any combo key closes the mic.
        source.Send(0x4D, down: false);
        Assert.False(ptt.IsActive);
        Assert.Equal(1, released);
    }

    [Fact]
    public void Controller_DefaultCombo_IsCtrlSpace_BackwardCompatible()
    {
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source);

        source.Send(PushToTalkController.VkControl, down: true);
        source.Send(PushToTalkController.VkSpace, down: true);
        Assert.True(ptt.IsActive);
        Assert.Equal("Ctrl+Space", ptt.Combo.Description);
    }

    [Fact]
    public void Controller_NonDefaultCombo_LogUsesComboDescription()
    {
        Assert.True(PttHotkeyCombo.TryParse("Alt+M", out var combo, out _));
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source, combo);
        var logs = new List<string>();
        ptt.Log += s => logs.Add(s);

        source.Send(0x12, down: true);
        source.Send(0x4D, down: true);
        source.Send(0x4D, down: false);

        Assert.Contains(logs, s => s.Contains("Alt+M held"));
        Assert.Contains(logs, s => s.Contains("Alt+M released"));
        Assert.Contains(logs, s => s.Contains("first M down observed"));
    }

    [Fact]
    public void Controller_ShiftedCombo_RequiresShiftKey()
    {
        Assert.True(PttHotkeyCombo.TryParse("Shift+F5", out var combo, out _));
        using var source = new FakeKeyboardSource();
        using var ptt = new PushToTalkController(source, combo);

        source.Send(0x74 /* F5 */, down: true);
        Assert.False(ptt.IsActive); // F5 alone is not enough
        source.Send(0x10 /* Shift */, down: true);
        Assert.True(ptt.IsActive);
    }
}
