using CloudJump.Brain.Decider;
using CloudJump.Safety;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// Tests for the Decider→Safety advisor bridge (P2-7). The invariant under
/// test (DESIGN §6.4/§9): the brain may only ADD caution; it can never clear
/// a flag the heuristic floor or the user already set.
/// </summary>
public class DeciderRiskAdvisorTests
{
    // ---- fakes ------------------------------------------------------------

    private sealed class StubDecider(Func<DeciderQuestion, DeciderAnswer> handler) : IDecider
    {
        public string Name => "stub";
        public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
            => Task.FromResult(handler(question));
    }

    // Stub whose AskAsync returns a caller-supplied task (for timeout cases).
    private sealed class StubTaskDecider(Func<DeciderQuestion, Task<DeciderAnswer>> handler) : IDecider
    {
        public string Name => "stub";
        public Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
            => handler(question);
    }

    private static RiskyAnswer Risky(bool isRisky, double confidence = 0.9, string? reason = "flagged by brain")
        => new() { Type = "is_risky", AnsweredBy = "stub", IsRisky = isRisky, Confidence = confidence, Reason = reason };

    private static RiskAssessment Heuristic(RiskCategory category, bool needsConfirmation)
        => new() { Category = category, NeedsConfirmation = needsConfirmation, Source = "heuristic" };

    // ---- risky answer -> assessment with the right category ---------------

    [Fact]
    public async Task RiskyAnswer_ProducesConfirmationWithInferredCategory()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(true)));
        var intent = new ActionIntent("send", Text: "hello world", Target: "mail@example.com");

        var assessment = await advisor.AdviseAsync(intent);

        Assert.NotNull(assessment);
        Assert.True(assessment!.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, assessment.Category);
        Assert.Equal("flagged by brain", assessment.Reason);
        Assert.StartsWith("brain:", assessment.Source);
    }

    [Fact]
    public async Task RiskyAnswer_DeleteIntent_YieldsDeleteCategory()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(true)));
        var assessment = await advisor.AdviseAsync(new ActionIntent("run", Detail: "uninstall app"));

        Assert.NotNull(assessment);
        Assert.True(assessment!.NeedsConfirmation);
        Assert.Equal(RiskCategory.Delete, assessment.Category);
    }

    [Fact]
    public async Task RiskyAnswer_UnknownCategory_IsNone_ConfirmationStillRaised()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(true)));
        var assessment = await advisor.AdviseAsync(new ActionIntent("do", Detail: "something unusual"));

        Assert.NotNull(assessment);
        Assert.True(assessment!.NeedsConfirmation);
        Assert.Equal(RiskCategory.None, assessment.Category);
    }

    // ---- safe answer does not reduce an existing assessment (merge) -------

    [Fact]
    public async Task SafeAnswer_Abstains_AndMergeKeepsExistingRisk()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(false, reason: "looks fine to me")));

        var intent = new ActionIntent("send", Text: "update");
        var opinion = await advisor.AdviseAsync(intent);

        Assert.Null(opinion); // abstain — no path that clears risk

        var heuristic = Heuristic(RiskCategory.Send, needsConfirmation: true);
        var merged = RiskClassifier.Merge(heuristic, opinion);
        Assert.True(merged.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, merged.Category);
    }

    [Fact]
    public async Task SafeAnswer_DoesNotRaiseConfirmationWhenNothingElseFlagged()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(false)));
        var opinion = await advisor.AdviseAsync(new ActionIntent("click", Target: "ok button"));

        var heuristic = RiskAssessment.Clear;
        var merged = RiskClassifier.Merge(heuristic, opinion);
        Assert.False(merged.NeedsConfirmation); // safe opinion adds nothing
    }

    [Fact]
    public async Task RiskyOpinion_MergedOntoCleanHeuristic_RaisesConfirmation()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(true, reason: "sensitive page")));
        var opinion = await advisor.AdviseAsync(new ActionIntent("type", Detail: "purchase form"));

        Assert.NotNull(opinion);
        var merged = RiskClassifier.Merge(RiskAssessment.Clear, opinion);
        Assert.True(merged.NeedsConfirmation);
        Assert.Equal(RiskCategory.Pay, merged.Category);
        Assert.Equal("sensitive page", merged.Reason);
    }

    // ---- disabled brain -> no-op ------------------------------------------

    [Fact]
    public async Task DisabledBrain_Abstains()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => Risky(true)), enabled: false);
        Assert.Null(await advisor.AdviseAsync(new ActionIntent("send", Text: "x")));
    }

    [Fact]
    public async Task NullDecider_Abstains()
    {
        var advisor = new DeciderRiskAdvisor(decider: null);
        Assert.Null(await advisor.AdviseAsync(new ActionIntent("send", Text: "x")));
    }

    // ---- malformed / timeout / failure -> no-risk-lowering fallback --------

    [Fact]
    public async Task MalformedAnswer_WrongType_Abstains()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => new SpeechForMeAnswer
        {
            Type = "speech_for_me", AnsweredBy = "stub", IsForMe = true, Confidence = 1.0
        }));
        Assert.Null(await advisor.AdviseAsync(new ActionIntent("send", Text: "x")));
    }

    [Fact]
    public async Task ThrowingDecider_Abstains()
    {
        var advisor = new DeciderRiskAdvisor(new StubDecider(_ => throw new InvalidOperationException("boom")));
        var opinion = await advisor.AdviseAsync(new ActionIntent("send", Text: "x"));
        Assert.Null(opinion);

        // Merge with an abstaining advisor must never clear an existing flag.
        var merged = RiskClassifier.Merge(Heuristic(RiskCategory.Send, needsConfirmation: true), opinion);
        Assert.True(merged.NeedsConfirmation);
    }

    [Fact]
    public async Task Timeout_Abstains()
    {
        // A decider that never answers: the adapter's linked CTS must fire the
        // OperationCanceledException timeout branch (not a safe-answer abstention).
        var never = new TaskCompletionSource<DeciderAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var advisor = new DeciderRiskAdvisor(
            new StubTaskDecider(_ => never.Task),
            timeoutMilliseconds: 50);
        Assert.Null(await advisor.AdviseAsync(new ActionIntent("send", Text: "x")));
    }

    // ---- question mapping ---------------------------------------------------

    [Fact]
    public void ToRiskyQuestion_MapsIntentFields()
    {
        var q = DeciderRiskAdvisor.ToRiskyQuestion(
            new ActionIntent("send", Text: "hello", Target: "mailto:a@b.c", Detail: "via outlook"));

        Assert.Equal("is_risky", q.SchemaName);
        Assert.Equal("send mailto:a@b.c", q.StepDescription);
        Assert.Equal("hello via outlook", q.Context);
    }
}
