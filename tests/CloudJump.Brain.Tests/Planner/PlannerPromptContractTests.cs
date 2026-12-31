using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using Xunit;

namespace CloudJump.Brain.Tests.Planner;

/// <summary>
/// CR-V2 F3: the shipped prompts/tool-schemas must only teach commands the gated
/// executor actually accepts. The executor caps scroll amount at 20 and wait at 5000ms
/// and rejects key combinations on press — the prompt text must not advertise more.
/// </summary>
public class PlannerPromptContractTests
{
    [Theory]
    [InlineData(SessionMode.DryRun)]
    [InlineData(SessionMode.Background)]
    [InlineData(SessionMode.Guide)]
    public void BuildSystemPrompt_TeachesOnlyExecutorAcceptedCommands(SessionMode mode)
    {
        var prompt = PlannerPrompts.BuildSystemPrompt(mode);

        // press: single keys only — no combination examples
        Assert.DoesNotContain("ctrl+t", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("key combinations are NOT supported", prompt, StringComparison.OrdinalIgnoreCase);

        // scroll: amount bound disclosed
        Assert.Contains("amount 1-20", prompt, StringComparison.OrdinalIgnoreCase);

        // wait: cap disclosed
        Assert.Contains("max 5000", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SystemPromptConstant_TeachesOnlyExecutorAcceptedCommands()
    {
        var prompt = PlannerPrompts.SystemPrompt;

        Assert.DoesNotContain("ctrl+t", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("key combinations are NOT supported", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("amount 1-20", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("max 5000", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToolSchemas_OnlyAdvertiseExecutorAcceptedCommands()
    {
        var tools = PlannerTools.GetAll();

        var press = tools.Single(t => t.Name == "press");
        Assert.DoesNotContain("ctrl+t", press.JsonSchema, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Single key only", press.JsonSchema);
        Assert.Contains("NOT supported", press.JsonSchema);

        var scroll = tools.Single(t => t.Name == "scroll");
        Assert.Contains("1-20", scroll.JsonSchema);
        Assert.Contains("\"maximum\":20", scroll.JsonSchema);

        var wait = tools.Single(t => t.Name == "wait");
        Assert.Contains("max 5000", wait.JsonSchema);
        Assert.Contains("\"maximum\":5000", wait.JsonSchema);
    }
}