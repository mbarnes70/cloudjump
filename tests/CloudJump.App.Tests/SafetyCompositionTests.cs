/// <summary>
/// D-phase2b (t_bbe6883d): pins the CoordinateInputEnabled kill-switch wiring
/// from AppSettings.General.CoordinateInputEnabled through the settings-aware
/// SafetyComposition.Create overload into InputService.CoordinateInputEnabled.
/// D-phase2c (t_b3eef3dc): wires DeciderRiskAdvisor into SafetyComposition,
/// deduplicates Create overloads, and exposes RiskAdvisor as a test seam.
/// Headless: compositions are constructed but StartMonitoring is never called,
/// no live UIA is touched, and no real input is injected.
/// </summary>
namespace CloudJump.App.Tests;

using System.Threading;
using System.Threading.Tasks;
using CloudJump.App;
using CloudJump.Brain.Decider;
using CloudJump.Core.Settings;
using CloudJump.Safety;
using Xunit;

public sealed class SafetyCompositionTests
{
    #region CoordinateInputEnabled Tests (existing, updated signature)

    [Fact]
    public void Create_settingsAware_switchOn_enables_coordinate_input()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.General.CoordinateInputEnabled = true;

        using var composition = SafetyComposition.Create(settings, new SafetyConfig(), SessionMode.DryRun);

        Assert.True(composition.Input.CoordinateInputEnabled,
            "CoordinateInputEnabled=true in settings must wire through to InputService");
    }

    [Fact]
    public void Create_settingsAware_switchOff_disables_coordinate_input()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.General.CoordinateInputEnabled = false;

        using var composition = SafetyComposition.Create(settings, new SafetyConfig(), SessionMode.DryRun);

        Assert.False(composition.Input.CoordinateInputEnabled,
            "CoordinateInputEnabled=false in settings must keep the coordinate path disabled");
    }

    [Fact]
    public void Create_legacyOverload_defaults_coordinate_input_off()
    {
        // Fail-closed: the legacy overload (no settings) must leave coordinate
        // input disabled — behavior identical to the kill-switch being OFF.
        using var composition = SafetyComposition.Create(new SafetyConfig(), SessionMode.DryRun);

        Assert.False(composition.Input.CoordinateInputEnabled,
            "Legacy overload must default the coordinate kill-switch to OFF");
    }

    #endregion

    #region RiskAdvisor Wiring Tests (new for CJ-CR-4)

    [Fact]
    public void Create_nullSettings_advisor_is_null()
    {
        // Legacy overload forwards to settings-aware with null settings.
        // No endpoint configured → advisor must be null (Tier-1 only, no network calls).
        using var composition = SafetyComposition.Create(new SafetyConfig(), SessionMode.DryRun);

        Assert.Null(composition.RiskAdvisor);
    }

    [Fact]
    public void Create_emptyEndpoint_advisor_is_null()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = ""; // Explicitly empty → no advisor

        using var composition = SafetyComposition.Create(settings, new SafetyConfig(), SessionMode.DryRun);

        Assert.Null(composition.RiskAdvisor);
    }

    [Fact]
    public void Create_withEndpoint_advisor_is_DeciderRiskAdvisor()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "http://127.0.0.1:19999/v1"; // Configured endpoint
        settings.Connections.LlmModel = "test-model";

        using var composition = SafetyComposition.Create(settings, new SafetyConfig(), SessionMode.DryRun);

        Assert.NotNull(composition.RiskAdvisor);
        Assert.IsType<DeciderRiskAdvisor>(composition.RiskAdvisor);
    }

    [Fact]
    public async Task Create_withEndpoint_deadEndpoint_assessSafeIntent_noException_returnsSafeAssessment()
    {
        // Fail-closed: when the decider endpoint is unreachable, the advisor abstains,
        // and the Tier-1 heuristic floor determines the result. No exception should escape.
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "http://127.0.0.1:19998/v1"; // Unreachable port
        settings.Connections.TimeoutSeconds = 1; // Fast timeout

        using var composition = SafetyComposition.Create(settings, new SafetyConfig(), SessionMode.DryRun);

        // A safe intent: no risk keywords → Tier-1 says safe.
        var intent = new ActionIntent(
            Action: "click",
            Target: "notepad window button");

        // AssessAsync should complete without throwing; floor is preserved on error.
        RiskAssessment assessment = await composition.Safety.AssessAsync(intent);

        Assert.False(assessment.NeedsConfirmation);
        Assert.Equal(RiskCategory.None, assessment.Category);
    }

    [Fact]
    public async Task Create_withEndpoint_deadEndpoint_assessRiskyIntent_returnsRiskyFromFloor()
    {
        // When the endpoint fails, Tier-1 heuristic floor must still flag risky actions.
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "http://127.0.0.1:19997/v1"; // Unreachable
        settings.Connections.TimeoutSeconds = 1;

        using var composition = SafetyComposition.Create(settings, new SafetyConfig(), SessionMode.DryRun);

        // A risky intent: delete keyword → Tier-1 should flag it.
        var intent = new ActionIntent(
            Action: "delete",
            Target: "temporary files");

        RiskAssessment assessment = await composition.Safety.AssessAsync(intent);

        Assert.True(assessment.NeedsConfirmation);
        Assert.Equal(RiskCategory.Delete, assessment.Category);
    }

    [Fact]
    public void Create_legacyAndSettingsNull_produce_same_advisorNull()
    {
        // Dedup verification: both overloads must delegate to the same path.
        using var compositionLegacy = SafetyComposition.Create(new SafetyConfig(), SessionMode.DryRun);
        using var compositionSettingsNull = SafetyComposition.Create(null, new SafetyConfig(), SessionMode.DryRun);

        // Both should have null advisor (no endpoint configured).
        Assert.Null(compositionLegacy.RiskAdvisor);
        Assert.Null(compositionSettingsNull.RiskAdvisor);

        // Both should have the same CoordinateInputEnabled state.
        bool legacyCoord = compositionLegacy.Input.CoordinateInputEnabled;
        bool settingsNullCoord = compositionSettingsNull.Input.CoordinateInputEnabled;
        Assert.Equal(legacyCoord, settingsNullCoord);
    }

    #endregion
}