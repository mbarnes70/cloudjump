using System;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Safety.Tests;

/// <summary>
/// P2-25: end-to-end drive-mode takeover-guard tests — the real wiring of
/// SafetyService (as the IActionGate) in front of InputService + FakeInputSink.
/// Asserts the fake sink records nothing after a takeover/kill-switch trigger,
/// and that background vs drive never leak into each other.
/// </summary>
public class DriveTakeoverGuardTests
{
    private const uint OurTag = 0x434A0002;

    private sealed record Rig(
        SafetyService Safety,
        InputService Input,
        FakeInputSink Sink,
        FakeRawInputMonitor Monitor);

    private static Rig MakeRig(SessionMode mode = SessionMode.Drive)
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        var sink = new FakeInputSink();
        var driver = new FakeUIAPatternDriver();
        // Wire the same release path the App uses: stop ⇒ ForceReleaseAll.
        Action? release = null;
        var safety = new SafetyService(cfg, initialMode: mode,
            rawInputMonitor: monitor, syntheticInputTag: OurTag,
            releaseHeldInput: () => release?.Invoke());
        var input = new InputService(driver, sink, safety,
            pacer: _ => Task.CompletedTask);
        release = input.ForceReleaseAll;
        safety.StartMonitoring();
        return new Rig(safety, input, sink, monitor);
    }

    private static InputRequest DrivePress(uint vk = 0x41) => new()
    {
        Kind = InputActionKind.PressKey,
        Mode = InputMode.Drive,
        VirtualKey = vk,
    };

    private static RawInputEvent UserMove() => new(RawInputKind.MouseMove, 0, IntPtr.Zero, 0);
    private static RawInputEvent Esc() => new(RawInputKind.KeyDown, 0x1B, IntPtr.Zero, 0);

    // ===== Takeover stops drive-mode emission =====

    [Fact]
    public async Task Takeover_DuringBatch_FutureDriveEmissionIsSuppressed()
    {
        var rig = MakeRig();
        rig.Safety.BeginBatch();

        // First action goes through while the batch runs.
        var before = await rig.Input.ExecuteAsync(DrivePress());
        Assert.True(before.Succeeded);
        int recordsBefore = rig.Sink.SendInputsCalls.Count;
        Assert.True(recordsBefore > 0);

        // The user grabs control.
        rig.Monitor.Feed(UserMove());
        Assert.True(rig.Safety.IsStopped);
        Assert.Equal(StopReason.Takeover, rig.Safety.CurrentStopReason);

        // Nothing further reaches the sink after the trigger.
        var after = await rig.Input.ExecuteAsync(DrivePress());
        Assert.False(after.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, after.FailReason);
        Assert.Equal(recordsBefore, rig.Sink.SendInputsCalls.Count);
    }

    [Fact]
    public async Task Takeover_TriggersForceRelease_OfHeldDriveInput()
    {
        var rig = MakeRig();
        rig.Safety.BeginBatch();

        // Hold a key down in drive mode (e.g. "hold W to walk").
        var hold = await rig.Input.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.PressKey,
            Mode = InputMode.Drive,
            VirtualKey = 0x57, // W
            Hold = true,
        });
        Assert.True(hold.Succeeded);
        Assert.Equal(1, rig.Input.Ledger.Count);

        // Takeover: stop releases held input via ForceReleaseAll.
        rig.Monitor.Feed(UserMove());
        Assert.True(rig.Safety.IsStopped);
        Assert.Equal(0, rig.Input.Ledger.Count);

        // The release batch went out as one tagged key-up.
        var release = rig.Sink.SendInputsCalls[^1];
        Assert.Single(release.Records);
        Assert.False(release.Records[0].IsDown);
        Assert.Equal(0x57u, release.Records[0].Vk);
        Assert.Equal(OurTag, release.DExtraInfo);
    }

    // ===== Esc-twice kill switch stops drive-mode emission =====

    [Fact]
    public async Task EscTwice_KillSwitch_DriveEmissionStops()
    {
        var rig = MakeRig();
        // No batch active: a lone Esc during drive-mode idling is not a takeover
        // (batchActive=false), so the Esc-twice kill switch is the trigger.
        var before = await rig.Input.ExecuteAsync(DrivePress());
        Assert.True(before.Succeeded);
        int count = rig.Sink.SendInputsCalls.Count;

        rig.Monitor.Feed(Esc());
        rig.Monitor.Feed(Esc());

        Assert.True(rig.Safety.IsStopped);
        Assert.Equal(StopReason.KillSwitch, rig.Safety.CurrentStopReason);

        var after = await rig.Input.ExecuteAsync(DrivePress());
        Assert.False(after.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, after.FailReason);
        Assert.Equal(count, rig.Sink.SendInputsCalls.Count);
    }

    // ===== The agent's own tagged input never trips the guard =====

    [Fact]
    public async Task TaggedOwnInput_DuringBatch_DoesNotStopEmission()
    {
        var rig = MakeRig();
        rig.Safety.BeginBatch();

        // The agent's own synthetic input, observed by the hooks, carries the tag.
        rig.Monitor.Feed(new RawInputEvent(RawInputKind.MouseMove, 0,
            new IntPtr(unchecked((int)OurTag)), 0));
        Assert.False(rig.Safety.IsStopped);

        // Emission continues: the next drive action still goes out, tagged.
        var result = await rig.Input.ExecuteAsync(DrivePress(0x42));
        Assert.True(result.Succeeded);
        Assert.All(rig.Sink.SendInputsCalls, c => Assert.Equal(OurTag, c.DExtraInfo));
    }

    // ===== Fail-closed: an unusable safety layer suppresses everything =====

    [Fact]
    public async Task HookFailure_FailsClosed_NoDriveEmission()
    {
        // Kill switch enabled (default), no monitor: StartMonitoring must stop the session.
        var cfg = new SafetyConfig { DriveOptIn = true };
        var sink = new FakeInputSink();
        using var safety = new SafetyService(cfg, initialMode: SessionMode.Drive);
        var input = new InputService(new FakeUIAPatternDriver(), sink, safety,
            pacer: _ => Task.CompletedTask);

        Assert.False(safety.StartMonitoring());
        Assert.Equal(StopReason.HookFailure, safety.CurrentStopReason);

        var result = await input.ExecuteAsync(DrivePress());
        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, result.FailReason);
        Assert.Empty(sink.SendInputsCalls);
    }

    [Fact]
    public async Task TruncatedSendInput_FailsClosed_DownWithoutUpReported()
    {
        var rig = MakeRig();
        rig.Sink.SendInputSucceeds = false;

        var result = await rig.Input.ExecuteAsync(DrivePress());

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.SendInputTruncated, result.FailReason);
        // Only the truncated down call was attempted; no key-up followed.
        Assert.Single(rig.Sink.SendInputsCalls);
    }

    // ===== Background vs drive never leak =====

    [Fact]
    public async Task BackgroundSession_DriveRequest_Vetoed_NoRecordsEmitted()
    {
        var rig = MakeRig(SessionMode.Background);
        rig.Safety.BeginBatch();

        var result = await rig.Input.ExecuteAsync(DrivePress());

        Assert.False(result.Succeeded);
        Assert.Equal(InputFailReason.Vetoed, result.FailReason);
        Assert.Contains("background", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rig.Sink.SendInputsCalls);
    }

    [Fact]
    public async Task BackgroundSession_BackgroundRequest_PostsOnly_NeverTaggedSendInput()
    {
        var rig = MakeRig(SessionMode.Background);
        rig.Safety.BeginBatch();

        // A background plan (UIA invoke) never emits drive-tagged input.
        var result = await rig.Input.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = new FakeUIAutomationAdapter().CreateElement("OK", "Button"),
        });

        // The UIA pattern path is outside this test's sink; what matters is
        // that no SendInput records were produced in background mode.
        Assert.Empty(rig.Sink.SendInputsCalls);
        Assert.Empty(rig.Sink.AllSentRecords);
    }

    [Fact]
    public async Task DriveSession_BackgroundRequest_Allowed_ButUsesNoSendInput()
    {
        var rig = MakeRig(SessionMode.Drive);
        rig.Safety.BeginBatch();

        var result = await rig.Input.ExecuteAsync(new InputRequest
        {
            Kind = InputActionKind.Invoke,
            Mode = InputMode.Background,
            Element = new FakeUIAutomationAdapter().CreateElement("OK", "Button"),
        });

        // A drive-session background action goes through the UIA/raw-post path,
        // never the tagged SendInput path.
        Assert.Empty(rig.Sink.SendInputsCalls);
        Assert.Empty(rig.Sink.AllSentRecords);
    }
}
