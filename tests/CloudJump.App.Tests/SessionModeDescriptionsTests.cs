/// <summary>
/// FB-18 (F1/F2/F3): the honest no-op default. Verifies the shared wording
/// helpers used by both the onboarding dialog and the main-window mode
/// indicator: modes are described plainly (DryRun executes nothing), a no-op
/// completion names the mode with a next action, and a failure names the mode
/// + endpoint — never a bare "Failed".
/// </summary>
namespace CloudJump.App.Tests;

using CloudJump.App.Onboarding;
using CloudJump.Core.Settings;
using Xunit;

public class SessionModeDescriptionsTests
{
    // F1: each mode is described plainly and DryRun is flagged as the default.

    [Fact]
    public void Describe_DryRun_SaysDefaultAndExecutesNothing()
    {
        var text = SessionModeDescriptions.Describe(SessionMode.DryRun);
        Assert.Contains("default", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nothing", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SessionMode.Guide)]
    [InlineData(SessionMode.DryRun)]
    public void Describe_NoOpModes_SayExecuteNothing(SessionMode mode)
    {
        Assert.Contains("nothing", SessionModeDescriptions.Describe(mode), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SessionMode.Background)]
    [InlineData(SessionMode.Drive)]
    public void Describe_ExecutingModes_SayTheyExecute(SessionMode mode)
    {
        Assert.Contains("executes", SessionModeDescriptions.Describe(mode), StringComparison.OrdinalIgnoreCase);
    }

    // F2: the always-on indicator labels, and IsNoOp gating.

    [Theory]
    [InlineData(SessionMode.DryRun, "plan-only")]
    [InlineData(SessionMode.Guide, "explain-only")]
    [InlineData(SessionMode.Background, "UIA")]
    [InlineData(SessionMode.Drive, "opt-in")]
    public void Indicator_Modes_HaveHonestShortLabels(SessionMode mode, string expected)
    {
        Assert.Contains(expected, SessionModeDescriptions.Indicator(mode), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SessionMode.DryRun, true)]
    [InlineData(SessionMode.Guide, true)]
    [InlineData(SessionMode.Background, false)]
    [InlineData(SessionMode.Drive, false)]
    public void IsNoOp_MatchesPlanOnlyModes(SessionMode mode, bool expected)
        => Assert.Equal(expected, SessionModeDescriptions.IsNoOp(mode));

    [Fact]
    public void SwitchHint_NoOpMode_TellsUserHowToExecute()
    {
        var hint = SessionModeDescriptions.SwitchHint(SessionMode.DryRun);
        Assert.Contains("Background", hint);
        Assert.Contains("Settings", hint);
        Assert.Equal(string.Empty, SessionModeDescriptions.SwitchHint(SessionMode.Background));
    }

    // F3: a no-op completion names the mode and the next action.

    [Theory]
    [InlineData(SessionMode.DryRun)]
    [InlineData(SessionMode.Guide)]
    public void NoOpNote_NamesModeAndNextAction(SessionMode mode)
    {
        var note = SessionModeDescriptions.NoOpNote(mode);
        Assert.Contains(mode.ToString(), note);
        Assert.Contains("nothing was executed", note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Background", note);
    }

    // F3: failures name mode + endpoint; connection problems get a retry action.

    [Theory]
    [InlineData("connection refused")]
    [InlineData("The request timed out")]
    [InlineData("503 Service Unavailable")]
    public void FailureNote_ConnectionProblems_NameEndpointWithRetryAction(string error)
    {
        var note = SessionModeDescriptions.FailureNote(SessionMode.DryRun, error, "http://localhost:8080/v1");
        Assert.Contains("http://localhost:8080/v1", note);
        Assert.Contains("retry", note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailureNote_OtherError_NamesModeAndEndpoint()
    {
        var note = SessionModeDescriptions.FailureNote(SessionMode.Background, "planner returned garbage", "http://ep");
        Assert.Contains("Background", note);
        Assert.Contains("http://ep", note);
        Assert.Contains("planner returned garbage", note);
    }

    [Fact]
    public void FailureNote_EmptyEndpoint_AndEmptyError_AreStillHonest()
    {
        var note = SessionModeDescriptions.FailureNote(SessionMode.DryRun, "", "");
        Assert.Contains("DryRun", note);
        Assert.Contains("endpoint not configured", note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaxTurnsNote_NamesModeAndNoOpConsequence()
    {
        var note = SessionModeDescriptions.MaxTurnsNote(SessionMode.DryRun, null);
        Assert.Contains("DryRun", note);
        Assert.Contains("nothing was executed", note, StringComparison.OrdinalIgnoreCase);
    }

    // FB-3 regression guard for the F3 notes: MainWindow.xaml.cs must scrub
    // result.Error BEFORE passing it into FailureNote/MaxTurnsNote. These tests
    // pin the scrub-then-note composition the call site uses — a raw API key
    // must never survive into the note text.

    // Key-shaped secrets the App+Brain scrubbers actually cover (Brain masks
    // "sk-" + >=20 alnum, "Authorization: Bearer …" and token/secret= pairs).

    [Theory]
    [InlineData("provider said 500 for sk-AbCdEf12345678901234567890")]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secret failed")]
    [InlineData("https://ep/v1?token=SuperSecretKeyValue123456 failed")]
    public void FailureNote_WithScrubbedError_DoesNotContainSecret(string rawError)
    {
        var scrubbed = CloudJump.App.Security.SecretScrubber.Scrub(rawError);
        var note = SessionModeDescriptions.FailureNote(SessionMode.DryRun, scrubbed, "http://ep");
        Assert.DoesNotContain(rawError, note);
        Assert.DoesNotContain("SuperSecretKeyValue123456", note);
        Assert.DoesNotContain("sk-AbCdEf12345678901234567890", note);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9.secret", note);
    }

    [Fact]
    public void MaxTurnsNote_WithScrubbedError_DoesNotContainSecret()
    {
        var rawError = "turn limit hit while calling sk-AbCdEf12345678901234567890";
        var scrubbed = CloudJump.App.Security.SecretScrubber.Scrub(rawError);
        var note = SessionModeDescriptions.MaxTurnsNote(SessionMode.DryRun, scrubbed);
        Assert.DoesNotContain("sk-AbCdEf12345678901234567890", note);
    }

    // The connection heuristic underpins the "Provider unreachable at <endpoint>" wording.

    [Theory]
    [InlineData("socket hang up", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("connection refused", true)]
    [InlineData("Gateway 502", true)]
    public void LooksLikeConnectionProblem_ClassifiesErrors(string? error, bool expected)
        => Assert.Equal(expected, SessionModeDescriptions.LooksLikeConnectionProblem(error));
}
