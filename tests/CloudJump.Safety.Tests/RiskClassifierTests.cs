using System;
using Xunit;
using CloudJump.Safety;

namespace CloudJump.Safety.Tests;

public class RiskClassifierTests
{
    private static readonly SafetyConfig Default = new();

    [Fact]
    public void Send_Action_FlagsSend()
    {
        var r = RiskClassifier.Classify(new ActionIntent("send"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, r.Category);
        Assert.Equal("heuristic", r.Source);
    }

    [Fact]
    public void Delete_Action_FlagsDelete()
    {
        var r = RiskClassifier.Classify(new ActionIntent("delete file"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Delete, r.Category);
    }

    [Fact]
    public void Buy_Action_FlagsPay()
    {
        var r = RiskClassifier.Classify(new ActionIntent("buy now"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Pay, r.Category);
    }

    [Fact]
    public void Password_Action_FlagsCredentials()
    {
        var r = RiskClassifier.Classify(new ActionIntent("enter password"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Credentials, r.Category);
    }

    [Fact]
    public void Mailto_Target_FlagsOpenDangerous()
    {
        // V1.1 Tier 2 (D-16): an open intent with a mailto: target is the
        // dominant dangerous-open-target case — it now classifies as
        // OpenDangerous (superseding the pre-Tier-2 Send flagging of mailto).
        // Confirmation is still required; the Send class remains a matched
        // flag underneath for logging.
        var r = RiskClassifier.Classify(new ActionIntent("open", Target: "mailto:alice@example.com"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.OpenDangerous, r.Category);
    }

    [Fact]
    public void Keyword_InText_TriggersClassification()
    {
        var r = RiskClassifier.Classify(new ActionIntent("type", Text: "please send this email"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, r.Category);
    }

    [Fact]
    public void Case_Insensitive()
    {
        var r = RiskClassifier.Classify(new ActionIntent("SEND"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, r.Category);
    }

    [Fact]
    public void Confirmation_ToggledOff_StillReportsCategory_ButNoConfirmation()
    {
        var cfg = new SafetyConfig { ConfirmBeforeSend = false };
        var r = RiskClassifier.Classify(new ActionIntent("send"), cfg);
        Assert.False(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, r.Category);
        Assert.Contains("confirmation disabled", r.Reason);
    }

    [Fact]
    public void Severity_PayBeatsDelete()
    {
        var r = RiskClassifier.Classify(new ActionIntent("delete", Text: "pay"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Pay, r.Category);
    }

    [Fact]
    public void Severity_CredentialsBeatsPay()
    {
        var r = RiskClassifier.Classify(new ActionIntent("pay", Text: "password"), Default);
        Assert.True(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.Credentials, r.Category);
    }

    [Fact]
    public void Benign_Action_NoConfirmation()
    {
        var r = RiskClassifier.Classify(new ActionIntent("scroll"), Default);
        Assert.False(r.NeedsConfirmation);
        Assert.Equal(RiskCategory.None, r.Category);
        Assert.Null(r.Reason);
    }

    [Fact]
    public void NullIntent_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => RiskClassifier.Classify(null!, Default));
    }

    [Fact]
    public void NullConfig_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => RiskClassifier.Classify(new ActionIntent("send"), null!));
    }

    // ===== Merge (advisor can only add caution) =====

    [Fact]
    public void Merge_NullAdvisor_ReturnsHeuristic()
    {
        var h = RiskClassifier.Classify(new ActionIntent("send"), Default);
        var m = RiskClassifier.Merge(h, null);
        Assert.Same(h, m);
    }

    [Fact]
    public void Merge_ClearHeuristic_WithRiskyAdvisor_FlagsRisk()
    {
        var h = RiskAssessment.Clear;
        var advisor = new RiskAssessment { Category = RiskCategory.Pay, NeedsConfirmation = true, Source = "model" };
        var m = RiskClassifier.Merge(h, advisor);
        Assert.True(m.NeedsConfirmation);
        Assert.Equal(RiskCategory.Pay, m.Category);
        Assert.Equal("heuristic+model", m.Source);
    }

    [Fact]
    public void Merge_RiskyHeuristic_WithClearAdvisor_KeepsRisk()
    {
        var h = RiskClassifier.Classify(new ActionIntent("send"), Default);
        var advisor = new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = false, Source = "model" };
        var m = RiskClassifier.Merge(h, advisor);
        Assert.True(m.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, m.Category);
    }

    [Fact]
    public void Merge_BothClear_KeepsHeuristicProvenance()
    {
        var h = RiskAssessment.Clear;
        var advisor = new RiskAssessment { Category = RiskCategory.None, NeedsConfirmation = false, Source = "model" };
        var m = RiskClassifier.Merge(h, advisor);
        Assert.False(m.NeedsConfirmation);
        Assert.Equal("heuristic", m.Source);
    }
}