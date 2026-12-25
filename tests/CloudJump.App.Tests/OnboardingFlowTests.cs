/// <summary>
/// Tests for the first-run onboarding flow and dry-run readiness predicate.
/// P2-37: verifies "onboarding reaches dry-run without hand-holding" on fresh profile.
/// </summary>
#nullable disable warnings
namespace CloudJump.App.Tests;

using System;
using CloudJump.App.Onboarding;
using CloudJump.Brain;
using CloudJump.Core.Settings;
using Xunit;

public class OnboardingFlowTests
{
    [Theory]
    [InlineData("fake", "sample task", SessionMode.DryRun, true)]
    [InlineData("fake", "sample task", SessionMode.Guide, true)]
    [InlineData("fake", "sample task", SessionMode.Background, false)]
    [InlineData("fake", "sample task", SessionMode.Drive, false)]
    [InlineData("fake", "", SessionMode.DryRun, false)]
    [InlineData("fake", "  ", SessionMode.DryRun, false)]
    public void DryRunReadiness_FakeProvider_ReturnsExpected(
        string provider, string taskText, SessionMode mode, bool expected)
    {
        bool result = DryRunReadiness.Ready(provider, endpoint: "", model: "", taskText: taskText, mode: mode);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void DryRunReadiness_OpenAiProvider_RequiresValidEndpoint()
    {
        // No endpoint → not ready
        Assert.False(DryRunReadiness.Ready("openai-compatible", "", "gpt-4", "test", SessionMode.DryRun));

        // Invalid scheme → not ready
        Assert.False(DryRunReadiness.Ready("openai-compatible", "ftp://example.com", "gpt-4", "test", SessionMode.DryRun));
        Assert.False(DryRunReadiness.Ready("openai-compatible", "file:///tmp", "gpt-4", "test", SessionMode.DryRun));

        // Valid http/https → ready (with model)
        Assert.True(DryRunReadiness.Ready("openai-compatible", "http://localhost:8080/v1", "gpt-4", "test", SessionMode.DryRun));
        Assert.True(DryRunReadiness.Ready("openai-compatible", "https://api.example.com/v1", "gpt-4", "test", SessionMode.DryRun));

        // Valid endpoint but no model → not ready
        Assert.False(DryRunReadiness.Ready("openai-compatible", "http://localhost:8080/v1", "", "test", SessionMode.DryRun));
    }

    [Fact]
    public void OnboardingStepNames_ReturnsExpected()
    {
        Assert.Equal("What CloudJump does", OnboardingStepNames.GetTitle(OnboardingStep.Welcome));
        Assert.Equal("Pick a planner", OnboardingStepNames.GetTitle(OnboardingStep.Provider));
        Assert.Equal("Session modes — what each does", OnboardingStepNames.GetTitle(OnboardingStep.Modes));
        Assert.Equal("Privacy & your first dry-run", OnboardingStepNames.GetTitle(OnboardingStep.DryRunPrimer));
        Assert.Equal("?", OnboardingStepNames.GetTitle((OnboardingStep)99));
    }

    [Fact]
    public void GuideNarrations_ReturnsNarration()
    {
        Assert.Contains("Click", GuideNarrations.For("click"));
        Assert.Contains("Type text", GuideNarrations.For("type"));
        Assert.Contains("Press a key", GuideNarrations.For("key"));
        Assert.Contains("Scroll", GuideNarrations.For("scroll"));
        Assert.Contains("Open an app", GuideNarrations.For("open"));
        Assert.Contains("Wait", GuideNarrations.For("wait"));
        Assert.Contains("Task complete", GuideNarrations.For("done"));

        // Unknown action type gets fallback
        string unknown = GuideNarrations.For("unknown_action_type_xyz");
        Assert.Contains("unknown_action_type_xyz", unknown);
        Assert.Contains("planner-selected action", unknown);
    }

    [Fact]
    public void BuiltInDemoScript_ReturnsThreeStepScript()
    {
        var script = FakeScriptLoader.BuiltInDemoScript();

        Assert.NotNull(script);
        Assert.Equal(3, script.Count);

        // Step 1: open Notepad - verify it has the right structure
        Assert.NotNull(script[0].ToolCalls);
        Assert.True(script[0].ToolCalls.Count > 0);
        Assert.Equal("open", script[0].ToolCalls[0].Name);
        Assert.Equal("{\"target\": \"notepad\"}", script[0].ToolCalls[0].JsonArguments);
        Assert.Equal("tool_calls", script[0].FinishReason);

        // Step 2: type "Hello"
        Assert.NotNull(script[1].ToolCalls);
        Assert.True(script[1].ToolCalls.Count > 0);
        Assert.Equal("type", script[1].ToolCalls[0].Name);
        Assert.Contains("Hello", script[1].ToolCalls[0].JsonArguments);
        Assert.Equal("tool_calls", script[1].FinishReason);

        // Step 3: done
        Assert.NotNull(script[2].ToolCalls);
        Assert.True(script[2].ToolCalls.Count > 0);
        Assert.Equal("done", script[2].ToolCalls[0].Name);
        Assert.Equal("stop", script[2].FinishReason);
    }
}