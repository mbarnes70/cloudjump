/// <summary>
/// D-phase2b (t_bbe6883d): pins the CoordinateInputEnabled kill-switch wiring
/// from AppSettings.General.CoordinateInputEnabled through the settings-aware
/// SafetyComposition.Create overload into InputService.CoordinateInputEnabled.
/// Headless: compositions are constructed but StartMonitoring is never called,
/// no live UIA is touched, and no real input is injected.
/// NOTE: orchestrator-rebuilt 2026-12-23 — original delivery by freellmapi-2
/// (run 253, completed 09:21) was verified present at 09:43 and 10:03, then
/// destroyed by third-party tree interference before commit; see D-18.
/// </summary>
namespace CloudJump.App.Tests;

using CloudJump.App;
using CloudJump.Core.Settings;
using CloudJump.Safety;
using Xunit;

public sealed class SafetyCompositionTests
{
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
}