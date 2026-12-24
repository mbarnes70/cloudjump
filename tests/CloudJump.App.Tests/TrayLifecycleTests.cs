// FB-8 / T6b: headless unit tests for the tray lifecycle state machine
// (CloudJump.App.Tray.TrayLifecycle).
//
// All effects are injected recording delegates — no window, no P/Invoke, no
// VM. Pins the decision rules from PROPOSAL-window-ux.md §3.0/§5.1 plus the
// one-time minimize tip (user decision) and the exactly-once exit guarantee
// that protects the T6a ShutdownAsync re-entrancy seam.
namespace CloudJump.App.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using CloudJump.App.Tray;
using Xunit;

public sealed class TrayLifecycleTests
{
    /// <summary>
    /// Records effect calls in order. Log entries are prefixed "log:" so
    /// transition tests can assert on core effects only via Core().
    /// </summary>
    private sealed class Recorder
    {
        public List<string> Events { get; } = new();

        public void Add(string e)
        {
            lock (Events) Events.Add(e);
        }

        public string[] Core()
        {
            lock (Events) return Events.Where(e => !e.StartsWith("log:")).ToArray();
        }
    }

    private static TrayLifecycle Build(Recorder r)
    {
        return new TrayLifecycle(
            hideToTray: () => r.Add("hide"),
            showFromTray: () => r.Add("show"),
            disposeTrayIcon: () => r.Add("dispose"),
            invokeShutdownSequence: () => r.Add("shutdown"),
            showFirstMinimizeTip: () => r.Add("tip"),
            log: msg => r.Add("log:" + msg));
    }

    [Fact]
    public void CloseRequested_HidesToTray()
    {
        var r = new Recorder();
        var lc = Build(r);

        lc.OnCloseRequested();

        Assert.Equal(TrayState.HiddenToTray, lc.State);
        // X never terminates the process (FB-9 override); first hide shows the tip.
        Assert.Equal(new[] { "hide", "tip" }, r.Core());
    }

    [Fact]
    public void MinimizeRequested_HidesToTray()
    {
        var r = new Recorder();
        var lc = Build(r);

        lc.OnMinimizeRequested();

        Assert.Equal(TrayState.HiddenToTray, lc.State);
        Assert.Equal(new[] { "hide", "tip" }, r.Core());
    }

    [Fact]
    public void ActivateRequested_RestoresFromTray()
    {
        var r = new Recorder();
        var lc = Build(r);
        lc.OnCloseRequested();

        lc.OnActivateRequested();

        Assert.Equal(TrayState.Running, lc.State);
        Assert.Equal(new[] { "hide", "tip", "show" }, r.Core());
    }

    [Fact]
    public void ActivateRequested_WhileRunning_NoOp()
    {
        var r = new Recorder();
        var lc = Build(r);

        lc.OnActivateRequested();

        Assert.Equal(TrayState.Running, lc.State);
        Assert.Empty(r.Core()); // no double-show
    }

    [Fact]
    public void ExitRequested_DisposesTrayBeforeShutdown()
    {
        var r = new Recorder();
        var lc = Build(r);

        lc.OnExitRequested();

        Assert.Equal(TrayState.Exited, lc.State);
        // Icon gone BEFORE the shutdown sequence starts (no orphan tray entry).
        Assert.Equal(new[] { "dispose", "shutdown" }, r.Core());
    }

    [Fact]
    public void ExitRequested_InvokesShutdownExactlyOnce()
    {
        var r = new Recorder();
        var lc = Build(r);

        lc.OnExitRequested();
        lc.OnExitRequested();

        var core = r.Core();
        Assert.Equal(1, core.Count(e => e == "dispose"));
        Assert.Equal(1, core.Count(e => e == "shutdown"));
        Assert.Equal(TrayState.Exited, lc.State);
    }

    [Fact]
    public void ExitRequested_SecondCall_ProducesNoFurtherEffects()
    {
        var r = new Recorder();
        var lc = Build(r);
        lc.OnExitRequested();
        int countAfterFirst = r.Core().Length;

        lc.OnExitRequested();

        Assert.Equal(countAfterFirst, r.Core().Length);
        Assert.Equal(TrayState.Exited, lc.State);
    }

    [Fact]
    public void CloseOrActivate_AfterExit_NeverRevives()
    {
        var r = new Recorder();
        var lc = Build(r);
        lc.OnExitRequested();

        lc.OnCloseRequested();
        lc.OnMinimizeRequested();
        lc.OnActivateRequested();

        Assert.Equal(TrayState.Exited, lc.State);
        Assert.Equal(new[] { "dispose", "shutdown" }, r.Core()); // no hide/show after exit
    }

    [Fact]
    public void FirstHide_ShowsTipExactlyOnce_AcrossCycles()
    {
        var r = new Recorder();
        var lc = Build(r);

        lc.OnCloseRequested();  // first hide: tip shown
        lc.OnActivateRequested();
        lc.OnCloseRequested();  // second hide: tip suppressed

        var core = r.Core();
        Assert.Equal(1, core.Count(e => e == "tip"));
        Assert.Equal(new[] { "hide", "tip", "show", "hide" }, core);
        Assert.Equal(TrayState.HiddenToTray, lc.State);
    }

    [Fact]
    public void ExitRequested_FromHidden_DisposesAndShutsDown()
    {
        var r = new Recorder();
        var lc = Build(r);
        lc.OnCloseRequested();

        lc.OnExitRequested();

        Assert.Equal(TrayState.Exited, lc.State);
        Assert.Equal(new[] { "hide", "tip", "dispose", "shutdown" }, r.Core());
    }

    [Fact]
    public void HideWhileAlreadyHidden_NoDoubleHideEffect()
    {
        var r = new Recorder();
        var lc = Build(r);
        lc.OnCloseRequested();
        int countAfterFirst = r.Core().Length;

        lc.OnMinimizeRequested(); // duplicate while hidden

        Assert.Equal(countAfterFirst, r.Core().Length);
        Assert.Equal(TrayState.HiddenToTray, lc.State);
    }
}