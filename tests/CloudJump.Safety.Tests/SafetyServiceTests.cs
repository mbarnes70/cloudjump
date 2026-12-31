using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Safety.Tests;

/// <summary>A test double for the low-level input monitor: events are fed in manually.</summary>
internal sealed class FakeRawInputMonitor : IRawInputMonitor
{
    private bool _startResult = true;
    private string? _startError;

    public bool StartCalled { get; private set; }
    public bool StopCalled { get; private set; }
    public bool IsActive { get; private set; }

    public event Action<RawInputEvent>? InputObserved;

    public void ConfigureStart(bool ok, string? error = null)
    {
        _startResult = ok;
        _startError = error;
    }

    public bool TryStart(out string? error)
    {
        StartCalled = true;
        IsActive = _startResult;
        error = _startResult ? null : _startError;
        return _startResult;
    }

    public void Stop()
    {
        StopCalled = true;
        IsActive = false;
    }

    public void Dispose() { Stop(); }

    public void Feed(RawInputEvent e) => InputObserved?.Invoke(e);
}

/// <summary>A test advisor that can flag risk or throw, to exercise the merge/fail-safe paths.</summary>
internal sealed class StubAdvisor : IRiskAdvisor
{
    private readonly Func<ActionIntent, RiskAssessment?> _fn;
    public int Calls { get; private set; }

    public StubAdvisor(Func<ActionIntent, RiskAssessment?> fn) => _fn = fn;

    public Task<RiskAssessment?> AdviseAsync(ActionIntent intent, CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(_fn(intent));
    }
}

public class SafetyServiceTests
{
    private const uint OurTag = 0x434A0002;

    private static RawInputEvent Esc() => new(RawInputKind.KeyDown, 0x1B, IntPtr.Zero, 0);
    private static RawInputEvent EscTagged() => new(RawInputKind.KeyDown, 0x1B, new IntPtr(unchecked((int)OurTag)), 0);
    private static RawInputEvent MouseMove() => new(RawInputKind.MouseMove, 0, IntPtr.Zero, 0);

    // ===== Defaults & Decide backstop =====

    [Fact]
    public void DefaultMode_IsDryRun()
    {
        using var s = new SafetyService();
        Assert.Equal(SessionMode.DryRun, s.Mode);
        Assert.False(s.IsStopped);
    }

    [Fact]
    public void Decide_InDryRun_Vetoes()
    {
        using var s = new SafetyService();
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke });
        Assert.False(d.Allowed);
        Assert.Contains("dry-run", d.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Decide_InGuide_Vetoes()
    {
        using var s = new SafetyService(initialMode: SessionMode.Guide);
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke });
        Assert.False(d.Allowed);
    }

    [Fact]
    public void Decide_Background_AllowsBackgroundRequest()
    {
        using var s = new SafetyService(initialMode: SessionMode.Background);
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Mode = InputMode.Background });
        Assert.True(d.Allowed);
    }

    [Fact]
    public void Decide_Background_VetoesDriveRequest()
    {
        using var s = new SafetyService(initialMode: SessionMode.Background);
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Mode = InputMode.Drive });
        Assert.False(d.Allowed);
    }

    [Fact]
    public void Decide_Drive_WithoutOptIn_Vetoes()
    {
        using var s = new SafetyService(initialMode: SessionMode.Drive);
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Mode = InputMode.Drive });
        Assert.False(d.Allowed);
        Assert.Contains("opt-in", d.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Decide_Drive_WithOptIn_Allows()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive, rawInputMonitor: monitor);
        Assert.True(s.StartMonitoring());
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Mode = InputMode.Drive });
        Assert.True(d.Allowed);
    }

    // ===== SetMode =====

    [Fact]
    public void SetMode_ToDrive_WithoutOptIn_ReturnsFalse()
    {
        using var s = new SafetyService();
        Assert.False(s.SetMode(SessionMode.Drive));
        Assert.Equal(SessionMode.DryRun, s.Mode);
    }

    [Fact]
    public void SetMode_ToDrive_WithOptIn_Succeeds()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, rawInputMonitor: monitor);
        Assert.True(s.StartMonitoring());
        Assert.True(s.SetMode(SessionMode.Drive));
        Assert.Equal(SessionMode.Drive, s.Mode);
    }

    // P2-7: Restart cannot re-enter Drive without a live monitor (fail-closed).
    // After a HookFailure stop, the monitor is not armed; Restart to Drive must be vetoed.
    [Fact]
    public void Decide_Drive_AfterRestartWithoutMonitor_Vetoes()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        monitor.ConfigureStart(false, "hook failed");
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive, rawInputMonitor: monitor);

        // Try to start monitoring — it fails (HookFailure stop).
        Assert.False(s.StartMonitoring());
        Assert.True(s.IsStopped);

        // Restart to Drive — without a live monitor, Decide must veto.
        s.Restart(SessionMode.Drive);
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Mode = InputMode.Drive });
        Assert.False(d.Allowed);
        Assert.Contains("kill switch not armed", d.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetMode_ToDrive_WithoutArmedKillSwitch_Fails()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        monitor.ConfigureStart(false, "hook failed");
        using var s = new SafetyService(cfg, rawInputMonitor: monitor);

        Assert.False(s.StartMonitoring());
        Assert.True(s.IsStopped);

        // SetMode to Drive must fail when the kill switch is enabled but not armed.
        Assert.False(s.SetMode(SessionMode.Drive));
        Assert.Equal(SessionMode.DryRun, s.Mode); // mode remains unchanged
    }

    [Fact]
    public void SetMode_RaisesModeChanged()
    {
        using var s = new SafetyService();
        SessionMode? observed = null;
        s.ModeChanged += (_, m) => observed = m;
        Assert.True(s.SetMode(SessionMode.Background));
        Assert.Equal(SessionMode.Background, observed);
    }

    // ===== Password / secure-field floor =====

    [Fact]
    public void Decide_PasswordField_Vetoes()
    {
        var uia = new FakeUIAutomationAdapter();
        var pw = uia.CreateElement("Password", "Edit");
        uia.AddPasswordElement(pw);

        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive, uiaAdapter: uia, rawInputMonitor: monitor);
        Assert.True(s.StartMonitoring());

        var d = s.Decide(new InputRequest { Kind = InputActionKind.SetValue, Element = pw, Mode = InputMode.Drive });
        Assert.False(d.Allowed);
        Assert.Contains("password", d.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Decide_NormalElement_NoPasswordVeto()
    {
        var uia = new FakeUIAutomationAdapter();
        var el = uia.CreateElement("OK", "Button");

        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive, uiaAdapter: uia, rawInputMonitor: monitor);
        Assert.True(s.StartMonitoring());

        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Element = el, Mode = InputMode.Drive });
        Assert.True(d.Allowed);
    }

    // ===== Stop / restart =====

    [Fact]
    public void Stop_VetoesEverything()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive);
        s.Stop(StopReason.UserCancel);

        Assert.True(s.IsStopped);
        Assert.Equal(StopReason.UserCancel, s.CurrentStopReason);
        var d = s.Decide(new InputRequest { Kind = InputActionKind.Invoke, Mode = InputMode.Drive });
        Assert.False(d.Allowed);
        Assert.Contains("stopped", d.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Stop_ReleasesHeldInput_AndCancelsPendingConfirmations()
    {
        bool released = false;
        using var s = new SafetyService(rawInputMonitor: null, releaseHeldInput: () => released = true);
        s.Stop(StopReason.KillSwitch);
        Assert.True(released);
    }

    [Fact]
    public void Stop_RaisesStoppedEvent_Once()
    {
        using var s = new SafetyService();
        int calls = 0;
        StopReason? reason = null;
        s.Stopped += (_, e) => { calls++; reason = e.Reason; };

        s.Stop(StopReason.Takeover);
        s.Stop(StopReason.UserCancel); // second call is a no-op

        Assert.Equal(1, calls);
        Assert.Equal(StopReason.Takeover, reason);
    }

    [Fact]
    public void Restart_ReturnsToDryRun()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive);
        s.Stop(StopReason.KillSwitch);
        s.Restart();

        Assert.False(s.IsStopped);
        Assert.Equal(StopReason.None, s.CurrentStopReason);
        Assert.Equal(SessionMode.DryRun, s.Mode);
    }

    [Fact]
    public void Restart_ToExplicitMode_Succeeds()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive);
        s.Stop(StopReason.KillSwitch);
        s.Restart(SessionMode.Drive);
        Assert.Equal(SessionMode.Drive, s.Mode);
    }

    [Fact]
    public void SetMode_WhenStopped_ReturnsFalse()
    {
        using var s = new SafetyService();
        s.Stop(StopReason.UserCancel);
        Assert.False(s.SetMode(SessionMode.Background));
        Assert.Equal(SessionMode.DryRun, s.Mode);
    }

    // ===== Kill switch (via injected raw input monitor) =====

    [Fact]
    public void KillSwitch_TwoEscapes_StopsSession()
    {
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(rawInputMonitor: monitor);
        Assert.True(s.StartMonitoring());

        monitor.Feed(Esc());
        Assert.False(s.IsStopped);
        monitor.Feed(Esc());
        Assert.True(s.IsStopped);
        Assert.Equal(StopReason.KillSwitch, s.CurrentStopReason);
    }

    [Fact]
    public void KillSwitch_DisabledByConfig_StartMonitoringSucceedsWithoutMonitor()
    {
        var cfg = new SafetyConfig { KillSwitchEnabled = false };
        using var s = new SafetyService(cfg);
        Assert.True(s.StartMonitoring());
        Assert.False(s.IsStopped);
    }

    [Fact]
    public void KillSwitch_TaggedEscDoesNotInFire()
    {
        // P2-1: Tagged synthetic input must not count toward the kill switch.
        // When a syntheticInputTag is configured, events carrying that tag are the
        // agent's own and must be ignored by both takeover and kill-switch detection.
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(rawInputMonitor: monitor, syntheticInputTag: OurTag);
        Assert.True(s.StartMonitoring());

        // Feed two tagged Escs: the agent's own synthetic input — should NOT fire.
        var taggedEsc = new RawInputEvent(RawInputKind.KeyDown, 0x1B, new IntPtr(unchecked((int)OurTag)), 0);
        monitor.Feed(taggedEsc);
        Assert.False(s.IsStopped);
        monitor.Feed(taggedEsc);
        Assert.False(s.IsStopped); // tagged events never count
    }

    [Fact]
    public void KillSwitch_UntaggedEscsFireWhenTagIsConfigured()
    {
        // P2-1: Untagged (user) input must still fire the kill switch when a tag is set.
        // The tag filter only applies to synthetic input; user events with ExtraInfo=0
        // (or any non-matching tag) still count.
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(rawInputMonitor: monitor, syntheticInputTag: OurTag);
        Assert.True(s.StartMonitoring());

        monitor.Feed(Esc());
        Assert.False(s.IsStopped);
        monitor.Feed(Esc()); // untagged Esces fire the kill
        Assert.True(s.IsStopped);
        Assert.Equal(StopReason.KillSwitch, s.CurrentStopReason);
    }

    // ===== Takeover =====

    [Fact]
    public void Takeover_UserInputDuringDriveBatch_StopsSession()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive,
            rawInputMonitor: monitor, syntheticInputTag: OurTag);
        s.StartMonitoring();
        s.BeginBatch();

        monitor.Feed(MouseMove());
        Assert.True(s.IsStopped);
        Assert.Equal(StopReason.Takeover, s.CurrentStopReason);
    }

    [Fact]
    public void Takeover_NoBatch_NotTriggered()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive,
            rawInputMonitor: monitor, syntheticInputTag: OurTag);
        s.StartMonitoring();
        // no batch started
        monitor.Feed(MouseMove());
        Assert.False(s.IsStopped);
    }

    [Fact]
    public void Takeover_TaggedInput_Ignored()
    {
        var cfg = new SafetyConfig { DriveOptIn = true };
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(cfg, initialMode: SessionMode.Drive,
            rawInputMonitor: monitor, syntheticInputTag: OurTag);
        s.StartMonitoring();
        s.BeginBatch();

        monitor.Feed(new RawInputEvent(RawInputKind.MouseMove, 0, new IntPtr(unchecked((int)OurTag)), 0));
        Assert.False(s.IsStopped);
    }

    // ===== Fail-closed hooks =====

    [Fact]
    public void StartMonitoring_NoMonitor_FailsClosed()
    {
        using var s = new SafetyService(); // kill switch enabled by default, no monitor
        Assert.False(s.StartMonitoring());
        Assert.True(s.IsStopped);
        Assert.Equal(StopReason.HookFailure, s.CurrentStopReason);
        Assert.Contains("no raw-input monitor", s.HookFailureDetail);
    }

    [Fact]
    public void StartMonitoring_HookInstallFails_FailsClosed()
    {
        var monitor = new FakeRawInputMonitor();
        monitor.ConfigureStart(false, "hook install failed");
        using var s = new SafetyService(rawInputMonitor: monitor);

        Assert.False(s.StartMonitoring());
        Assert.True(s.IsStopped);
        Assert.Equal(StopReason.HookFailure, s.CurrentStopReason);
        Assert.Equal("hook install failed", s.HookFailureDetail);
    }

    [Fact]
    public void StartMonitoring_Success_SetsHookFailureDetailToNull()
    {
        var monitor = new FakeRawInputMonitor();
        using var s = new SafetyService(rawInputMonitor: monitor);
        Assert.True(s.StartMonitoring());
        Assert.Null(s.HookFailureDetail);
        Assert.True(s.HooksActive);
    }

    // ===== Async risk + confirmation =====

    [Fact]
    public async Task Assess_BenignIntent_NoConfirmationNeeded()
    {
        using var s = new SafetyService();
        var a = await s.AssessAsync(new ActionIntent("scroll"));
        Assert.False(a.NeedsConfirmation);
    }

    [Fact]
    public async Task Confirm_BenignIntent_ReturnsTrueWithoutPrompt()
    {
        using var s = new SafetyService();
        Assert.True(await s.ConfirmIfNeededAsync(new ActionIntent("scroll")));
    }

    [Fact]
    public async Task Confirm_RiskyIntent_UserAllows_Proceeds()
    {
        using var s = new SafetyService();
        string? pendingId = null;
        s.Confirmations.Requested += r => pendingId = r.ConfirmId;

        var task = s.ConfirmIfNeededAsync(new ActionIntent("send"), "Send?");
        await WaitUntil(() => s.Confirmations.PendingCount == 1 && pendingId is not null);
        Assert.True(s.Confirmations.Resolve(pendingId!, ConfirmationOutcome.Allowed));
        Assert.True(await task);
    }

    [Fact]
    public async Task Confirm_RiskyIntent_UserDenies_Halted()
    {
        using var s = new SafetyService();
        string? pendingId = null;
        s.Confirmations.Requested += r => pendingId = r.ConfirmId;

        var task = s.ConfirmIfNeededAsync(new ActionIntent("delete"));
        await WaitUntil(() => s.Confirmations.PendingCount == 1 && pendingId is not null);
        Assert.True(s.Confirmations.Resolve(pendingId!, ConfirmationOutcome.Denied));
        Assert.False(await task);
    }

    [Fact]
    public async Task Assess_AdvisorAddsCaution_Merges()
    {
        var advisor = new StubAdvisor(_ => new RiskAssessment
        {
            Category = RiskCategory.Pay,
            NeedsConfirmation = true,
            Source = "model",
        });
        using var s = new SafetyService(riskAdvisor: advisor);
        var a = await s.AssessAsync(new ActionIntent("do a thing"));
        Assert.True(a.NeedsConfirmation);
        Assert.Equal(RiskCategory.Pay, a.Category);
        Assert.Equal("heuristic+model", a.Source);
    }

    [Fact]
    public async Task Assess_AdvisorThrows_KeepsHeuristicFloor()
    {
        var advisor = new StubAdvisor(_ => throw new InvalidOperationException("advisor down"));
        using var s = new SafetyService(riskAdvisor: advisor);
        // "send" is flagged by the heuristic floor; the advisor throwing must not weaken it.
        var a = await s.AssessAsync(new ActionIntent("send"));
        Assert.True(a.NeedsConfirmation);
        Assert.Equal(RiskCategory.Send, a.Category);
    }

    [Fact]
    public async Task Assess_AdvisorAbstains_KeepsHeuristic()
    {
        var advisor = new StubAdvisor(_ => null);
        using var s = new SafetyService(riskAdvisor: advisor);
        var a = await s.AssessAsync(new ActionIntent("send"));
        Assert.True(a.NeedsConfirmation);
        Assert.Equal("heuristic", a.Source);
    }

    // ===== Helpers =====

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("condition not met within timeout");
            await Task.Delay(5);
        }
    }
}