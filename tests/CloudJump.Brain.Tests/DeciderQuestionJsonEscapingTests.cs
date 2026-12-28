using System.Text.Json;
using CloudJump.Brain.Decider;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// CJ-CR-3 (REDO, t_1a90b0f8): behavioral tests for JSON escaping in the
/// bounded decider questions' ToPromptJson(). Payloads containing newlines,
/// tabs, quotes, Windows backslash paths, or control characters (U+0000-U+001F)
/// must always produce valid JSON that round-trips to the original values —
/// the pre-fix hand-rolled escaper left control characters raw and
/// JsonDocument.Parse rejected the output. The emitted shape for inputs that
/// were already valid must stay byte-identical to the pre-fix output.
/// </summary>
public sealed class DeciderQuestionJsonEscapingTests
{
    /// <summary>
    /// A payload that breaks every naive escaper: CR, LF, tab, an embedded
    /// quote, a Windows backslash path, and raw control characters.
    /// </summary>
    private const string Nasty = "line1\r\nline2\t\"quoted\" C:\\Users\\mbarn\u0000\u0001";

    [Fact]
    public void SpeechForMeQuestion_NastyPayload_RoundTrips()
    {
        var json = new SpeechForMeQuestion(Nasty, "cloud jump", true).ToPromptJson();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(Nasty, root.GetProperty("transcript").GetString());
        Assert.Equal("cloud jump", root.GetProperty("wake_word").GetString());
        Assert.True(root.GetProperty("in_active_session").GetBoolean());
    }

    [Fact]
    public void StepDoneQuestion_NastyPayload_RoundTrips()
    {
        var json = new StepDoneQuestion(Nasty, Nasty).ToPromptJson();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(Nasty, root.GetProperty("step").GetString());
        Assert.Equal(Nasty, root.GetProperty("observation").GetString());
    }

    [Fact]
    public void RiskyQuestion_NastyPayload_RoundTrips()
    {
        var json = new RiskyQuestion(Nasty, Nasty).ToPromptJson();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(Nasty, root.GetProperty("step").GetString());
        Assert.Equal(Nasty, root.GetProperty("context").GetString());
    }

    [Fact]
    public void PlanStaleQuestion_NastyPayload_RoundTrips()
    {
        var json = new PlanStaleQuestion(Nasty, 42, Nasty).ToPromptJson();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(Nasty, root.GetProperty("plan_summary").GetString());
        Assert.Equal(42, root.GetProperty("seconds_since_last_verification").GetInt32());
        Assert.Equal(Nasty, root.GetProperty("screen_delta").GetString());

        // Null int?/string fields render as JSON null and still parse.
        var nullJson = new PlanStaleQuestion("plan", null, null).ToPromptJson();
        using var nullDoc = JsonDocument.Parse(nullJson);
        Assert.Equal(JsonValueKind.Null, nullDoc.RootElement.GetProperty("seconds_since_last_verification").ValueKind);
        Assert.Equal(JsonValueKind.Null, nullDoc.RootElement.GetProperty("screen_delta").ValueKind);
    }

    [Fact]
    public void ToPromptJson_SimpleAndEmbeddedQuoteInputs_PinnedByteForByte()
    {
        // Simple input: output must be byte-identical to the pre-fix hand-rolled shape.
        Assert.Equal(
            "{\"transcript\":\"hello\",\"wake_word\":\"cloud jump\",\"in_active_session\":false}",
            new SpeechForMeQuestion("hello", "cloud jump", false).ToPromptJson());

        // Embedded quote + backslash path (the pin the original shape test lacked):
        // a quote renders as \" and a backslash as \\ — the minimal RFC 8259
        // shape preserved by UnsafeRelaxedJsonEscaping (the default encoder and
        // UnicodeRanges.All would emit \u0022 and break byte-parity).
        Assert.Equal(
            "{\"step\":\"say \\\"delete\\\" in C:\\\\temp\",\"context\":null}",
            new RiskyQuestion("say \"delete\" in C:\\temp", null).ToPromptJson());
    }

    [Fact]
    public void ToPromptJson_OutputHasNoRawControlCharacters()
    {
        DeciderQuestion[] questions =
        [
            new SpeechForMeQuestion(Nasty, "cloud jump", true),
            new StepDoneQuestion(Nasty, Nasty),
            new RiskyQuestion(Nasty, Nasty),
            new PlanStaleQuestion(Nasty, 42, Nasty),
        ];

        foreach (var question in questions)
        {
            var json = question.ToPromptJson();

            // Must parse without error (throws on raw control characters).
            using var doc = JsonDocument.Parse(json);

            foreach (var c in json)
            {
                Assert.True(c >= 0x20,
                    $"raw control character U+{(int)c:X4} found in {question.SchemaName} prompt JSON");
            }
        }
    }
}