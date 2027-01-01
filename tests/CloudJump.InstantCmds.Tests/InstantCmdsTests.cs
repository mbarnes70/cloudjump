using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using Xunit;

namespace CloudJump.InstantCmds.Tests;

/// <summary>
/// Comprehensive tests for <see cref="InstantCommandMatcher"/> covering every grammar rule in docs/DESIGN.md §6.8
/// plus all negative cases required by the task spec.
/// </summary>
public sealed class InstantCommandMatcherTests
{
    // ===== Helpers =====

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => Now = Now.Add(by);
    }

    private static (InstantCommandMatcher Matcher, FakeClock Clock) NewMatcher(params string[] existingFolders)
    {
        var clock = new FakeClock();
        var folders = new HashSet<string>(existingFolders, StringComparer.OrdinalIgnoreCase);
        var matcher = new InstantCommandMatcher(() => clock.Now, folders.Contains);
        return (matcher, clock);
    }

    private static InstantCommand AssertMatch(InstantCommandMatcher m, string input, InstantCommandKind expectedKind, string? message = null)
    {
        Assert.True(m.TryMatch(input, out var cmd), message ?? $"Expected match for: {input}");
        Assert.NotNull(cmd);
        Assert.Equal(expectedKind, cmd!.Kind);
        return cmd!;
    }

    private static void AssertNoMatch(InstantCommandMatcher m, string input, string? message = null)
    {
        Assert.False(m.TryMatch(input, out _), message ?? $"Expected NO match for: {input}");
    }

    // ===== Scroll =====

    [Fact] public void Scroll_Up_DefaultCount3() => AssertMatch(NewMatcher().Matcher, "scroll up", InstantCommandKind.ScrollUp);
    [Fact] public void Scroll_Down_DefaultCount3() => AssertMatch(NewMatcher().Matcher, "scroll down", InstantCommandKind.ScrollDown);

    [Theory]
    [InlineData("scroll up 1", 1)]
    [InlineData("scroll up 5", 5)]
    [InlineData("scroll up 20", 20)]
    [InlineData("scroll down 7", 7)]
    [InlineData("scroll down 20", 20)]
    public void Scroll_WithValidCount_ParsesCorrectly(string input, int expected)
    {
        var (m, _) = NewMatcher();
        var kind = input.Contains("down") ? InstantCommandKind.ScrollDown : InstantCommandKind.ScrollUp;
        var cmd = AssertMatch(m, input, kind);
        Assert.Equal(expected, cmd.ScrollCount);
    }

    [Theory]
    [InlineData("scroll up 0")]
    [InlineData("scroll up 21")]
    [InlineData("scroll down 0")]
    [InlineData("scroll down 21")]
    [InlineData("scroll up -2")]
    [InlineData("scroll up abc")]
    [InlineData("scroll up 5.5")]
    [InlineData("scroll upwards")]
    [InlineData("scroll up5")]
    [InlineData("scroll sideways")]
    public void Scroll_InvalidCountOrForm_NoMatch(string input)
        => AssertNoMatch(NewMatcher().Matcher, input);

    [Fact]
    public void Scroll_MixedCase_Matches()
    {
        var m = NewMatcher().Matcher;
        AssertMatch(m, "SCROLL UP", InstantCommandKind.ScrollUp);
        var cmd = AssertMatch(m, "ScRoLl DoWn 4", InstantCommandKind.ScrollDown);
        Assert.Equal(4, cmd.ScrollCount);
    }

    [Fact]
    public void Scroll_ExtraWhitespace_Matches()
    {
        var m = NewMatcher().Matcher;
        AssertMatch(m, "  scroll up  ", InstantCommandKind.ScrollUp);
        var cmd = AssertMatch(m, "scroll   up   5", InstantCommandKind.ScrollUp);
        Assert.Equal(5, cmd.ScrollCount);
    }

    [Fact]
    public void Scroll_TrailingPeriod_Matches()
    {
        var m = NewMatcher().Matcher;
        AssertMatch(m, "scroll up.", InstantCommandKind.ScrollUp);
        AssertMatch(m, "scroll down 3!", InstantCommandKind.ScrollDown);
        AssertMatch(m, "scroll up?", InstantCommandKind.ScrollUp);
    }

    // ===== Tab =====

    [Theory]
    [InlineData("next tab")]
    [InlineData("NEXT TAB")]
    [InlineData("  next tab  ")]
    [InlineData("next   tab")]
    [InlineData("next tab.")]
    public void Tab_Next_Matches(string input) => AssertMatch(NewMatcher().Matcher, input, InstantCommandKind.NextTab);

    [Theory]
    [InlineData("previous tab")]
    [InlineData("prev tab")]
    [InlineData("PREVIOUS TAB")]
    [InlineData("prev   tab")]
    [InlineData("previous tab.")]
    public void Tab_Previous_Matches(string input) => AssertMatch(NewMatcher().Matcher, input, InstantCommandKind.PreviousTab);

    [Theory]
    [InlineData("next table")]
    [InlineData("prev")]
    [InlineData("next")]
    public void Tab_Negative_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    // ===== Zoom =====

    [Theory]
    [InlineData("zoom in")]
    [InlineData("ZOOM IN")]
    [InlineData("  zoom in  ")]
    [InlineData("zoom   in")]
    [InlineData("zoom in.")]
    public void Zoom_In_Matches(string input) => AssertMatch(NewMatcher().Matcher, input, InstantCommandKind.ZoomIn);

    [Theory]
    [InlineData("zoom out")]
    [InlineData("zoom   out")]
    [InlineData("zoom out.")]
    public void Zoom_Out_Matches(string input) => AssertMatch(NewMatcher().Matcher, input, InstantCommandKind.ZoomOut);

    [Theory]
    [InlineData("zoom")]
    [InlineData("zooming in")]
    [InlineData("zoom input")]
    public void Zoom_Negative_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    // ===== Press =====

    [Theory]
    [InlineData("press a", KeyName.A)]
    [InlineData("press z", KeyName.Z)]
    [InlineData("press 0", KeyName.D0)]
    [InlineData("press 9", KeyName.D9)]
    [InlineData("press enter", KeyName.Enter)]
    [InlineData("press esc", KeyName.Escape)]
    [InlineData("press escape", KeyName.Escape)]
    [InlineData("press tab", KeyName.Tab)]
    [InlineData("press space", KeyName.Space)]
    [InlineData("press backspace", KeyName.Backspace)]
    [InlineData("press delete", KeyName.Delete)]
    [InlineData("press home", KeyName.Home)]
    [InlineData("press end", KeyName.End)]
    [InlineData("press pageup", KeyName.PageUp)]
    [InlineData("press pagedn", KeyName.PageDown)]
    [InlineData("press pagedown", KeyName.PageDown)]
    [InlineData("press PageDown", KeyName.PageDown)]
    [InlineData("press PAGEDOWN", KeyName.PageDown)]
    [InlineData("press left", KeyName.Left)]
    [InlineData("press right", KeyName.Right)]
    [InlineData("press up", KeyName.Up)]
    [InlineData("press down", KeyName.Down)]
    [InlineData("press F1", KeyName.F1)]
    [InlineData("press F12", KeyName.F12)]
    [InlineData("press F24", KeyName.F24)]
    public void Press_SingleKey_ParsesCorrectly(string input, KeyName expected)
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, input, InstantCommandKind.PressKey);
        Assert.Equal(expected, cmd.Key);
        Assert.Equal(ModifierMask.None, cmd.Modifiers);
    }

    /// <summary>
    /// GEM-P2-1: "pagedown" is an alias of the abbreviated "pagedn" — both must map
    /// to KeyName.PageDown (vocabulary symmetry with "pageup").
    /// </summary>
    [Fact]
    public void Press_PageDownAliases_MapToSameKey()
    {
        var (m, _) = NewMatcher();
        Assert.True(m.TryMatch("press pagedn", out var abbreviated));
        Assert.True(m.TryMatch("press pagedown", out var full));
        Assert.NotNull(abbreviated);
        Assert.NotNull(full);
        Assert.Equal(KeyName.PageDown, abbreviated!.Key);
        Assert.Equal(KeyName.PageDown, full!.Key);
        Assert.Equal(InstantCommandKind.PressKey, full.Kind);
    }

    [Theory]
    [InlineData("press ctrl+t", ModifierMask.Ctrl, KeyName.T)]
    [InlineData("press ctrl+shift+esc", ModifierMask.Ctrl | ModifierMask.Shift, KeyName.Escape)]
    [InlineData("press alt+f4", ModifierMask.Alt, KeyName.F4)]
    [InlineData("press win+r", ModifierMask.Win, KeyName.R)]
    [InlineData("press shift+space", ModifierMask.Shift, KeyName.Space)]
    [InlineData("press ctrl+alt+del", ModifierMask.Ctrl | ModifierMask.Alt, KeyName.Delete)]
    [InlineData("press ctrl+shift+alt+delete", ModifierMask.Ctrl | ModifierMask.Shift | ModifierMask.Alt, KeyName.Delete)]
    public void Press_WithModifiers_ParsesCorrectly(string input, ModifierMask expectedMods, KeyName expectedKey)
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, input, InstantCommandKind.PressKey);
        Assert.Equal(expectedKey, cmd.Key);
        Assert.Equal(expectedMods, cmd.Modifiers);
    }

    [Theory]
    [InlineData("press F25")]
    [InlineData("press F0")]
    [InlineData("press ctrl+")]
    [InlineData("press")]
    [InlineData("press ctrl+foo")]
    [InlineData("press nosuchkey")]
    public void Press_Invalid_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    [Fact]
    public void Press_MixedCase_Matches()
    {
        var m = NewMatcher().Matcher;
        AssertMatch(m, "PRESS ENTER", InstantCommandKind.PressKey);
        AssertMatch(m, "Press Ctrl+T", InstantCommandKind.PressKey);
    }

    [Fact]
    public void Press_TrailingPeriod_Matches()
    {
        var m = NewMatcher().Matcher;
        AssertMatch(m, "press enter.", InstantCommandKind.PressKey);
    }

    // ===== Click =====

    [Theory]
    [InlineData("click", InstantCommandKind.Click)]
    [InlineData("double click", InstantCommandKind.DoubleClick)]
    [InlineData("double-click", InstantCommandKind.DoubleClick)]
    [InlineData("right click", InstantCommandKind.RightClick)]
    [InlineData("right-click", InstantCommandKind.RightClick)]
    public void Click_Variants_Match(string input, InstantCommandKind kind)
        => AssertMatch(NewMatcher().Matcher, input, kind);

    [Theory]
    [InlineData("clicks")]
    [InlineData("doubleclick")]
    [InlineData("right")]
    [InlineData("clicking")]
    public void Click_Negative_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    [Fact]
    public void Click_TrailingPeriod_Matches()
        => AssertMatch(NewMatcher().Matcher, "click.", InstantCommandKind.Click);

    [Fact]
    public void Click_MixedCase_Matches()
        => AssertMatch(NewMatcher().Matcher, "DOUBLE CLICK", InstantCommandKind.DoubleClick);

    // ===== Type =====

    [Fact]
    public void Type_Quoted_PreservesSpaces()
    {
        var cmd = AssertMatch(NewMatcher().Matcher, "type \"hello world\"", InstantCommandKind.TypeText);
        Assert.Equal("hello world", cmd.Text);
    }

    [Fact]
    public void Type_Unquoted_TakesRestOfLine()
    {
        var cmd = AssertMatch(NewMatcher().Matcher, "type hello world again", InstantCommandKind.TypeText);
        Assert.Equal("hello world again", cmd.Text);
    }

    [Theory]
    [InlineData("type \"hello\"", "hello")]
    [InlineData("type hello", "hello")]
    [InlineData("type \"\"", "")]
    public void Type_ParsedText_IsCorrect(string input, string expected)
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, input, InstantCommandKind.TypeText);
        Assert.Equal(expected, cmd.Text);
    }

    [Theory]
    [InlineData("type \"unterminated")]
    [InlineData("type")]
    [InlineData("type \"hello\" world")]
    public void Type_Invalid_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    [Fact]
    public void Type_MixedCase_Matches()
        => AssertMatch(NewMatcher().Matcher, "TYPE \"Mixed Case Text\"", InstantCommandKind.TypeText);

    // ===== Open =====

    [Theory]
    [InlineData("open https://example.com", OpenTargetKind.Url, "https://example.com")]
    [InlineData("open http://localhost:8080", OpenTargetKind.Url, "http://localhost:8080")]
    [InlineData("open mailto:someone@example.com", OpenTargetKind.Mailto, "mailto:someone@example.com")]
    public void Open_UrlAndMailto_ClassifiedCorrectly(string input, OpenTargetKind expectedKind, string expectedArg)
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, input, InstantCommandKind.Open);
        Assert.Equal(expectedKind, cmd.OpenTarget);
        Assert.Equal(expectedArg, cmd.OpenArgument);
    }

    [Fact]
    public void Open_FakeExistingFolder_ClassifiedAsFolder()
    {
        var (m, _) = NewMatcher("C:\\Users\\Me\\Documents", "/home/me/docs");
        var cmd = AssertMatch(m, "open C:\\Users\\Me\\Documents", InstantCommandKind.Open);
        Assert.Equal(OpenTargetKind.Folder, cmd.OpenTarget);
        Assert.Equal("C:\\Users\\Me\\Documents", cmd.OpenArgument);
    }

    [Fact]
    public void Open_RealTempFolder_ClassifiedAsFolder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cj-instantcmds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var matcher = new InstantCommandMatcher(); // default Directory.Exists
            var cmd = AssertMatch(matcher, "open " + dir, InstantCommandKind.Open);
            Assert.Equal(OpenTargetKind.Folder, cmd.OpenTarget);
            Assert.Equal(dir, cmd.OpenArgument);
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    [Fact]
    public void Open_KnownApp_ResolvesToCanonicalName()
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, "open notepad", InstantCommandKind.Open);
        Assert.Equal(OpenTargetKind.App, cmd.OpenTarget);
        Assert.Equal("notepad", cmd.OpenArgument);
    }

    /// <summary>
    /// User#3: a target that is neither a known app nor an existing folder/path must
    /// return NO match (defer to the planner) instead of emitting a bogus target that
    /// would fail downstream with "cannot find the file specified."
    /// </summary>
    [Theory]
    [InlineData("open C:\\does\\not\\exist")]
    [InlineData("open zzz_unknown_app_xyz")]
    [InlineData("open some random phrase")]
    public void Open_UnknownAppOrPath_NoMatch(string input)
        => AssertNoMatch(NewMatcher().Matcher, input);

    [Fact]
    public void Open_MixedCase_SchemeCaseInsensitive_TargetCasePreserved()
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, "OPEN HTTPS://Example.Com", InstantCommandKind.Open);
        Assert.Equal(OpenTargetKind.Url, cmd.OpenTarget);
        Assert.Equal("HTTPS://Example.Com", cmd.OpenArgument);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("open.")]
    public void Open_Invalid_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    // ===== User#3: multi-step commands must defer to the planner =====

    /// <summary>
    /// The exact user-reported regression: "open notepad and type hello world" used to
    /// be swallowed by MatchOpen as a single open whose target was the ENTIRE remainder
    /// ("notepad and type hello world"), producing "cannot find the file specified."
    /// It must now return NO instant match so the planner handles both steps.
    /// </summary>
    [Fact]
    public void UserIssue3_OpenNotepadAndType_NoInstantMatch()
    {
        var (m, _) = NewMatcher();
        AssertNoMatch(m, "open notepad and type hello world");
    }

    /// <summary>The sibling single-atomic case must STILL match (anti-regression).</summary>
    [Fact]
    public void UserIssue3_OpenNotepad_StillMatches()
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, "open notepad", InstantCommandKind.Open);
        Assert.Equal(OpenTargetKind.App, cmd.OpenTarget);
        Assert.Equal("notepad", cmd.OpenArgument);
    }

    [Theory]
    [InlineData("open notepad then scroll down")]
    [InlineData("open calc and press f5")]
    [InlineData("open explorer after login press win+e")]
    [InlineData("open notepad, then type hello")]
    [InlineData("open chrome and go to example.com")]
    public void Open_MultiStep_NoMatch(string input)
        => AssertNoMatch(NewMatcher().Matcher, input);

    [Theory]
    [InlineData("type hello and then click ok")]
    [InlineData("type hello then press enter")]
    [InlineData("type the text after warning click yes")]
    public void Type_MultiStep_NoMatch(string input)
        => AssertNoMatch(NewMatcher().Matcher, input);

    /// <summary>
    /// Quoted type text is explicit literal content — the multi-intent guard must NOT
    /// apply to it (quotes are the escape hatch for text containing "and"/verbs).
    /// </summary>
    [Fact]
    public void Type_QuotedTextWithKeywords_StillMatches()
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, "type \"hello and goodbye\"", InstantCommandKind.TypeText);
        Assert.Equal("hello and goodbye", cmd.Text);
    }

    [Theory]
    [InlineData("type hello world", "hello world")]
    [InlineData("type command", "command")]
    public void Type_SingleAtomic_StillMatches(string input, string expected)
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, input, InstantCommandKind.TypeText);
        Assert.Equal(expected, cmd.Text);
    }

    // ===== User#3 / CJ-P1-2: whole-word (not substring) keyword matching =====

    /// <summary>
    /// CJ-P1-2 word-boundary proof: "command" contains the substring "and" but must NOT
    /// be treated as the sequencing keyword "and". "open command prompt" therefore stays
    /// a single atomic open and resolves to the canonical app "cmd".
    /// </summary>
    [Fact]
    public void MultiIntent_WholeWordOnly_SubstringInsideWord_DoesNotTrigger()
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, "open command prompt", InstantCommandKind.Open);
        Assert.Equal(OpenTargetKind.App, cmd.OpenTarget);
        Assert.Equal("cmd", cmd.OpenArgument);
    }

    // ===== User#3: loose app-name resolution =====

    [Theory]
    [InlineData("open note pad", "notepad")]
    [InlineData("open NotePad", "notepad")]
    [InlineData("open notepad.exe", "notepad")]
    [InlineData("open NOTEPAD.EXE", "notepad")]
    [InlineData("open calculator", "calc")]
    [InlineData("open file explorer", "explorer")]
    [InlineData("open task manager", "taskmgr")]
    [InlineData("open google chrome", "chrome")]
    [InlineData("open microsoft edge", "msedge")]
    [InlineData("open powershell", "powershell")]
    public void Open_LooseAppName_ResolvesToCanonical(string input, string expectedCanonical)
    {
        var (m, _) = NewMatcher();
        var cmd = AssertMatch(m, input, InstantCommandKind.Open);
        Assert.Equal(OpenTargetKind.App, cmd.OpenTarget);
        Assert.Equal(expectedCanonical, cmd.OpenArgument);
    }

    // ===== Again / A Little More =====

    [Fact]
    public void Again_NoPriorScroll_NoMatch()
    {
        var (m, _) = NewMatcher();
        AssertNoMatch(m, "again");
        AssertNoMatch(m, "a little more");
    }

    [Fact]
    public void Again_WithinWindow_Matches()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up 5", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(2));
        var cmd = AssertMatch(m, "again", InstantCommandKind.Again);
        Assert.Equal(ScrollDirection.Up, cmd.Direction);
        Assert.Equal(5, cmd.ScrollCount);
    }

    [Fact]
    public void ALittleMore_WithinWindow_Matches()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll down", InstantCommandKind.ScrollDown);
        clock.Advance(TimeSpan.FromSeconds(10));
        var cmd = AssertMatch(m, "a little more", InstantCommandKind.Again);
        Assert.Equal(ScrollDirection.Down, cmd.Direction);
        Assert.Equal(3, cmd.ScrollCount);
    }

    [Fact]
    public void Again_AfterWindow_NoMatch()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up 7", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(16));
        AssertNoMatch(m, "again");
        AssertNoMatch(m, "a little more");
    }

    [Fact]
    public void Again_ExactlyAtBoundary_15s_Matches()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up 2", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(15));
        AssertMatch(m, "again", InstantCommandKind.Again);
    }

    [Fact]
    public void Again_DoesNotRefreshWindow()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up 4", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(14));
        AssertMatch(m, "again", InstantCommandKind.Again);
        clock.Advance(TimeSpan.FromSeconds(2));
        AssertNoMatch(m, "again");
    }

    [Fact]
    public void Again_NewScrollResetsWindow()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up 1", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(20));
        AssertNoMatch(m, "again");
        AssertMatch(m, "scroll down 9", InstantCommandKind.ScrollDown);
        clock.Advance(TimeSpan.FromSeconds(2));
        var cmd = AssertMatch(m, "again", InstantCommandKind.Again);
        Assert.Equal(9, cmd.ScrollCount);
        Assert.Equal(ScrollDirection.Down, cmd.Direction);
    }

    [Fact]
    public void Again_MixedCase_Matches()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(1));
        AssertMatch(m, "AGAIN", InstantCommandKind.Again);
    }

    [Fact]
    public void Again_TrailingPeriod_Matches()
    {
        var (m, clock) = NewMatcher();
        AssertMatch(m, "scroll up", InstantCommandKind.ScrollUp);
        clock.Advance(TimeSpan.FromSeconds(1));
        AssertMatch(m, "again.", InstantCommandKind.Again);
    }

    // ===== Edge / Non-Match =====

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("hello world")]
    [InlineData("scroll")]
    [InlineData("press")]
    [InlineData("type")]
    [InlineData("open")]
    [InlineData("zoom")]
    [InlineData("next")]
    [InlineData("prev")]
    public void NonCommands_NoMatch(string input) => AssertNoMatch(NewMatcher().Matcher, input);

    [Fact]
    public void NullInput_NoMatch()
    {
        var m = NewMatcher().Matcher;
        Assert.False(m.TryMatch(null!, out _));
    }

    // ===== Wire Protocol Serialization (requirement 4) =====

    [Fact]
    public void InstantCommand_RoundTrips_Through_SystemTextJson()
    {
        InstantCommand original = new()
        {
            Kind = InstantCommandKind.PressKey,
            Key = KeyName.T,
            Modifiers = ModifierMask.Ctrl | ModifierMask.Shift,
        };
        string json = JsonSerializer.Serialize(original);
        InstantCommand? back = JsonSerializer.Deserialize<InstantCommand>(json);
        Assert.NotNull(back);
        Assert.Equal(original, back);
    }

    [Fact]
    public void InstantCommand_TypeText_RoundTrips()
    {
        InstantCommand original = new()
        {
            Kind = InstantCommandKind.TypeText,
            Text = "hello world",
        };
        string json = JsonSerializer.Serialize(original);
        InstantCommand? back = JsonSerializer.Deserialize<InstantCommand>(json);
        Assert.NotNull(back);
        Assert.Equal(original, back);
    }

    [Fact]
    public void InstantCommand_Open_RoundTrips()
    {
        InstantCommand original = new()
        {
            Kind = InstantCommandKind.Open,
            OpenTarget = OpenTargetKind.Url,
            OpenArgument = "https://example.com",
        };
        string json = JsonSerializer.Serialize(original);
        InstantCommand? back = JsonSerializer.Deserialize<InstantCommand>(json);
        Assert.NotNull(back);
        Assert.Equal(original, back);
    }
}