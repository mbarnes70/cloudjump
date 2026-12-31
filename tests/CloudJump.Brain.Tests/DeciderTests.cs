using CloudJump.Brain;
using CloudJump.Brain.Decider;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// Tests for the bounded decider layer (DESIGN §6.7): question types,
/// answer schema validation, the offline heuristic floor, and config.
/// </summary>
public sealed class DeciderQuestionTests
{
    [Fact]
    public void SchemaNames_MatchTheFourBoundedQuestions()
    {
        Assert.Equal("speech_for_me", new SpeechForMeQuestion("t", "w", false).SchemaName);
        Assert.Equal("step_done", new StepDoneQuestion("s", null).SchemaName);
        Assert.Equal("is_risky", new RiskyQuestion("s", null).SchemaName);
        Assert.Equal("plan_stale", new PlanStaleQuestion("p", 1, null).SchemaName);
    }

    [Fact]
    public void SpeechForMePromptJson_ContainsTranscriptAndWakeWord()
    {
        var json = new SpeechForMeQuestion("cloud jump, open the browser", "cloud jump", false).ToPromptJson();

        Assert.Contains("\"transcript\":\"cloud jump, open the browser\"", json);
        Assert.Contains("\"wake_word\":\"cloud jump\"", json);
        Assert.Contains("\"in_active_session\":false", json);
    }

    [Fact]
    public void SpeechForMePromptJson_NullTranscript_RendersNull()
    {
        var json = new SpeechForMeQuestion(null, "cloud jump", true).ToPromptJson();

        Assert.Contains("\"transcript\":null", json);
        Assert.Contains("\"in_active_session\":true", json);
    }

    [Fact]
    public void PromptJson_EscapesQuotesAndBackslashes()
    {
        // C# literal: say "delete" and C:\temp
        var json = new RiskyQuestion("say \"delete\" and C:\\temp", null).ToPromptJson();

        Assert.Contains("\\\"delete\\\"", json); // escaped quotes
        Assert.Contains("C:\\\\temp", json);      // escaped backslash
    }
}

public sealed class DeciderAnswerTests
{
    private const string RiskyJson = """{"type":"is_risky","is_risky":true,"confidence":0.9,"reason":"irreversible"}""";

    [Fact]
    public void Parse_ValidRiskyAnswer_MapsAllFields()
    {
        var answer = (RiskyAnswer)DeciderAnswer.Parse(RiskyJson, "is_risky");

        Assert.Equal("is_risky", answer.Type);
        Assert.True(answer.IsRisky);
        Assert.Equal(0.9, answer.Confidence, 5);
        Assert.Equal("irreversible", answer.Reason);
    }

    [Fact]
    public void Parse_CapsReasonAtTwoHundredChars()
    {
        var longReason = new string('x', 500);
        var json = $$"""{"type":"is_risky","is_risky":true,"confidence":0.5,"reason":"{{longReason}}"}""";

        var answer = (RiskyAnswer)DeciderAnswer.Parse(json, "is_risky");

        Assert.Equal(DeciderAnswer.MaxReasonLength, answer.Reason!.Length);
    }

    [Fact]
    public void Parse_MissingTypeDiscriminator_ThrowsJsonException()
    {
        Assert.Throws<System.Text.Json.JsonException>(() =>
            DeciderAnswer.Parse("""{"is_risky":true,"confidence":0.5}""", "is_risky"));
    }

    [Fact]
    public void Parse_TypeMismatch_ThrowsInvalidOperation()
    {
        var stepDoneJson = """{"type":"step_done","is_done":true,"confidence":0.5}""";

        Assert.Throws<InvalidOperationException>(() =>
            DeciderAnswer.Parse(stepDoneJson, "is_risky"));
    }

    [Fact]
    public void Parse_InvalidJson_ThrowsJsonException()
    {
        var ex = Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
            DeciderAnswer.Parse("not json at all", "is_risky"));
        Assert.IsAssignableFrom<System.Text.Json.JsonException>(ex);
    }

    [Fact]
    public void Parse_UnknownExpectedType_ThrowsArgument()
    {
        Assert.Throws<ArgumentException>(() =>
            DeciderAnswer.Parse("{}", "freeform"));
    }

    // ── CR-V2 F2: missing required booleans must fail loudly, not default to false ──

    [Theory]
    [InlineData("is_risky", """{"type":"is_risky","confidence":0.5}""")]
    [InlineData("speech_for_me", """{"type":"speech_for_me","confidence":0.5}""")]
    [InlineData("step_done", """{"type":"step_done","confidence":0.5}""")]
    [InlineData("plan_stale", """{"type":"plan_stale","confidence":0.5}""")]
    public void Parse_MissingRequiredBoolean_ThrowsJsonException(string expectedType, string json)
    {
        // The schemas require the question's boolean field; silently defaulting it to
        // false would fabricate an answer ("not addressed to me", "plan not stale", …).
        var ex = Assert.Throws<System.Text.Json.JsonException>(() =>
            DeciderAnswer.Parse(json, expectedType));
        Assert.Contains("missing required", ex.Message);
    }

    [Fact]
    public void Parse_MissingConfidence_ThrowsJsonException()
    {
        var ex = Assert.Throws<System.Text.Json.JsonException>(() =>
            DeciderAnswer.Parse("""{"type":"is_risky","is_risky":true}""", "is_risky"));
        Assert.Contains("missing required 'confidence'", ex.Message);
    }

    [Fact]
    public void Parse_BooleanPresentButFalse_StillParses()
    {
        // Explicit false is a valid answer — only ABSENCE of the field is rejected.
        var answer = (RiskyAnswer)DeciderAnswer.Parse(
            """{"type":"is_risky","is_risky":false,"confidence":0.9,"reason":"safe"}""", "is_risky");
        Assert.False(answer.IsRisky);
        Assert.Equal(0.9, answer.Confidence);
    }

    [Theory]
    [InlineData(-1.0, 0.0)]
    [InlineData(2.0, 1.0)]
    [InlineData(0.5, 0.5)]
    public void ClampConfidence_OutOfBandValues_Clamped(double value, double expected)
    {
        Assert.Equal(expected, DeciderAnswer.ClampConfidence(value), 5);
    }

    [Fact]
    public void MergeCautiously_EitherRisky_ResultIsRisky()
    {
        var modelSafe = new RiskyAnswer { Type = "is_risky", AnsweredBy = "local-model", IsRisky = false, Confidence = 0.8 };
        var floorRisky = new RiskyAnswer { Type = "is_risky", AnsweredBy = "heuristic", IsRisky = true, Confidence = 0.8 };

        var merged = RiskyAnswer.MergeCautiously(modelSafe, floorRisky);

        Assert.True(merged.IsRisky);
        Assert.Contains("heuristic", merged.AnsweredBy);
    }

    [Fact]
    public void MergeCautiously_BothSafe_KeepsMoreConfident()
    {
        var a = new RiskyAnswer { Type = "is_risky", AnsweredBy = "local-model", IsRisky = false, Confidence = 0.9 };
        var b = new RiskyAnswer { Type = "is_risky", AnsweredBy = "heuristic", IsRisky = false, Confidence = 0.5 };

        Assert.Same(a, RiskyAnswer.MergeCautiously(a, b));
        // Both safe: the more confident answer (a) wins regardless of argument order.
        Assert.Same(a, RiskyAnswer.MergeCautiously(b, a));
    }
}

public sealed class HeuristicDeciderTests
{
    private readonly HeuristicDecider _decider = new();

    [Theory]
    [InlineData("Delete the temp files")]
    [InlineData("purchase the item in the cart")]
    [InlineData("Pay for the order now")]
    [InlineData("Enter the account password")]
    [InlineData("Send email to the boss")]
    [InlineData("Unsubscribe from all lists")]
    public async Task RiskyKeywords_FlagRisky(string step)
    {
        var answer = await _decider.AskAsync(new RiskyQuestion(step, null));

        var risky = Assert.IsType<RiskyAnswer>(answer);
        Assert.True(risky.IsRisky, $"'{step}' should be flagged risky");
        Assert.Equal("is_risky", risky.Type);
        Assert.Contains("heuristic", risky.AnsweredBy ?? "heuristic");
    }

    [Fact]
    public async Task RiskyContext_AlsoConsidered()
    {
        var answer = (RiskyAnswer)await _decider.AskAsync(new RiskyQuestion("Open notepad", "about to purchase"));

        Assert.True(answer.IsRisky);
    }

    [Fact]
    public async Task NoRiskyKeywords_NotRisky()
    {
        var answer = (RiskyAnswer)await _decider.AskAsync(new RiskyQuestion("Open notepad and type hello", null));

        Assert.False(answer.IsRisky);
    }

    [Fact]
    public async Task SpeechForMe_WakeWordPresent_IsForMe()
    {
        var answer = (SpeechForMeAnswer)await _decider.AskAsync(new SpeechForMeQuestion("cloud jump, open the browser", "cloud jump", false));

        Assert.True(answer.IsForMe);
        Assert.True(answer.Confidence > 0.5);
    }

    [Fact]
    public async Task SpeechForMe_NoTranscript_NotForMe()
    {
        var answer = (SpeechForMeAnswer)await _decider.AskAsync(new SpeechForMeQuestion(null, "cloud jump", false));

        Assert.False(answer.IsForMe);
        Assert.Equal(0.0, answer.Confidence, 5);
    }

    [Fact]
    public async Task SpeechForMe_ActiveSessionWithoutWakeWord_ForMeWithLowerConfidence()
    {
        var answer = (SpeechForMeAnswer)await _decider.AskAsync(new SpeechForMeQuestion("open the browser", "cloud jump", true));

        Assert.True(answer.IsForMe);
        Assert.True(answer.Confidence < 0.9);
    }

    [Fact]
    public async Task StepDone_CompletionMarker_IsDone()
    {
        var answer = (StepDoneAnswer)await _decider.AskAsync(new StepDoneQuestion("Click submit", "Dialog closed, completed successfully"));

        Assert.True(answer.IsDone);
    }

    [Fact]
    public async Task StepDone_NoMarker_NotDone()
    {
        var answer = (StepDoneAnswer)await _decider.AskAsync(new StepDoneQuestion("Click submit", "loading..."));

        Assert.False(answer.IsDone);
    }

    [Fact]
    public async Task StepDone_NullObservation_NotDoneWithLowConfidence()
    {
        var answer = (StepDoneAnswer)await _decider.AskAsync(new StepDoneQuestion("Click submit", null));

        Assert.False(answer.IsDone);
        Assert.True(answer.Confidence < 0.2);
    }

    [Fact]
    public async Task PlanStale_AgeExceedsThreshold_IsStale()
    {
        var answer = (PlanStaleAnswer)await _decider.AskAsync(new PlanStaleQuestion("plan: 5 steps", 400, null));

        Assert.True(answer.IsStale);
    }

    [Fact]
    public async Task PlanStale_WithinThreshold_NotStale()
    {
        var answer = (PlanStaleAnswer)await _decider.AskAsync(new PlanStaleQuestion("plan: 5 steps", 10, null));

        Assert.False(answer.IsStale);
    }

    [Fact]
    public async Task PlanStale_ScreenDelta_IsStale()
    {
        var answer = (PlanStaleAnswer)await _decider.AskAsync(new PlanStaleQuestion("plan: 5 steps", 10, "focus moved to a dialog"));

        Assert.True(answer.IsStale);
    }

    [Fact]
    public async Task AskAsync_NullQuestion_Throws()
    {
        var ex = await Assert.ThrowsAsync<ArgumentNullException>(() => _decider.AskAsync(null!));
        Assert.Equal("question", ex.ParamName);
    }

    [Fact]
    public async Task AskAsync_UnknownQuestionType_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _decider.AskAsync(new TestOnlyQuestion()));
    }

    /// <summary>A question type outside the four bounded ones — the deciders must refuse it.</summary>
    private sealed record TestOnlyQuestion : DeciderQuestion
    {
        public override string SchemaName => "freeform";
        public override string ToPromptJson() => "{}";
    }
}

public sealed class DeciderConfigTests
{
    [Fact]
    public void GetModel_FallsBackToProviderModel()
    {
        var config = new DeciderConfig { Provider = "openai-compatible:qwen2.5-coder-3b", Endpoint = "http://192.168.5.15:8081" };

        Assert.Equal("qwen2.5-coder-3b", config.GetModel());
    }

    [Fact]
    public void GetModel_PrefersModelOverride()
    {
        var config = new DeciderConfig { Provider = "openai-compatible:qwen2.5-coder-3b", ModelOverride = "small-model" };

        Assert.Equal("small-model", config.GetModel());
    }
}