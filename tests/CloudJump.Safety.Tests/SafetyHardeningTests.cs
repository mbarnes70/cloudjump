using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using CloudJump.Safety;

namespace CloudJump.Safety.Tests;

/// <summary>
/// Regression tests for the safety-hardening batch: CJ-P1-1 (hook-thread
/// decoupling + watchdog), CJ-P1-11 (dangerous-open allowlist + normalization),
/// CJ-P1-2 (auto-proceed never fires for OpenDangerous/Credentials/Pay) and
/// CJ-P2-7 (monitor can recover after a failed start).
/// </summary>
public class SafetyHardeningTests
{
    // ===== CJ-P1-1: observations leave the hook thread through a queue =====

    private static readonly SafetyConfig Default = new();

    [Fact]
    public void InputEventPump_PostNeverBlocks_WhileSubscriberIsSlow()
    {
        using var pump = new InputEventPump();
        using var gate = new ManualResetEventSlim(false);
        pump.Observed += _ => { gate.Wait(TimeSpan.FromSeconds(5)); }; // slow subscriber

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++)
            pump.Post(RawInputEvent.Key(0x41));
        sw.Stop();

        // If Post were synchronous, 100 events × a blocked subscriber would
        // take ≥ the subscriber's stall. Queueing must return ~instantly.
        Assert.True(sw.ElapsedMilliseconds < 500,
            $"posting 100 events took {sw.ElapsedMilliseconds} ms — Post is blocking");
    }

    [Fact]
    public async Task InputEventPump_QueueDrains_AllEventsDelivered()
    {
        using var pump = new InputEventPump();
        const int count = 500;
        int delivered = 0;
        using var done = new CountdownEvent(count);
        pump.Observed += _ => { Interlocked.Increment(ref delivered); done.Signal(); };

        for (int i = 0; i < count; i++)
            pump.Post(RawInputEvent.Key(0x41, i));

        Assert.True(done.Wait(TimeSpan.FromSeconds(10)), $"queue did not drain: {delivered}/{count} delivered");
        Assert.Equal(count, Volatile.Read(ref delivered));
        await Task.CompletedTask;
    }

    [Fact]
    public void InputEventPump_ThrowsFromSubscriber_DoNotKillThePump()
    {
        using var pump = new InputEventPump();
        using var done = new CountdownEvent(1);
        pump.Observed += e => { if (e.Vk == 0x41) throw new InvalidOperationException("boom"); };
        // First delivery throws; the pump must survive and keep delivering.
        pump.Observed += _ => done.Signal();

        pump.Post(RawInputEvent.Key(0x41)); // throws (contained by the pump)
        pump.Post(RawInputEvent.Key(0x42)); // must still be delivered

        Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "pump died after a throwing subscriber");
    }

    [Fact]
    public void Win32RawInputMonitor_CanStartStopRestart_HooksRecover()
    {
        // CJ-P2-7 regression: before the per-start-state fix, any aborted start
        // poisoned the shared _abort flag and every later TryStart failed. A
        // start → stop → start cycle must re-arm cleanly. Tolerates hosts
        // where LL hooks cannot be installed at all (fail-closed, not a bug),
        // but the error must never be the stale-abort timeout.
        var monitor = new Win32RawInputMonitor();
        try
        {
            Assert.True(monitor.TryStart(out string? err1) || !string.IsNullOrEmpty(err1),
                "TryStart must always set an error when it fails");
            monitor.Stop();
            Assert.False(monitor.IsActive);

            bool ok2 = monitor.TryStart(out string? err2);
            if (!ok2)
            {
                // Only acceptable on a host without an interactive desktop.
                Assert.DoesNotContain("did not signal within 5 seconds", err2);
                return;
            }
            Assert.True(monitor.IsActive);
            monitor.Stop();
            Assert.False(monitor.IsActive);
        }
        finally
        {
            monitor.Dispose();
        }
    }

    // ===== CJ-P1-11: dangerous-open allowlist + normalization =====

    [Theory]
    [InlineData("C:\\temp\\payload.exe")]
    [InlineData("C:\\temp\\payload.exe.")]        // trailing dot stripped by Windows
    [InlineData("C:\\temp\\payload.exe ")]        // trailing space stripped by Windows
    [InlineData("payload.scr")]
    [InlineData("payload.hta")]
    [InlineData("payload.vbs")]
    [InlineData("payload.cpl")]
    [InlineData("payload.appref-ms")]
    [InlineData("\\\\evil\\share\\run.cmd")]       // UNC
    [InlineData("//evil/share/run.cmd")]           // UNC via forward slashes
    [InlineData("file://evil/share/run.cmd")]      // remote share inside file: scheme
    [InlineData("https://evil.tld/payload.exe?a=1")] // query string must not hide .exe
    [InlineData("https://evil.tld/payload.msi#frag")]
    [InlineData("powershell")]                     // bare LOLBin
    [InlineData("rundll32")]
    [InlineData("C:\\Windows\\System32\\mshta")]
    [InlineData("teams://custom")]                 // scheme not in allowlist
    [InlineData("mailto:alice@example.com")]
    public void IsDangerousOpenTarget_FlagsNormalizedDangerousTargets(string target)
    {
        Assert.True(RiskClassifier.IsDangerousOpenTarget(target, Default), target);
    }

    [Theory]
    [InlineData("notepad")]
    [InlineData("calc")]
    [InlineData("C:\\Users\\me\\Documents\\report.txt")]
    [InlineData("C:\\Windows\\explorer")]
    [InlineData("https://example.com/settings/display.html")]
    [InlineData("ms-settings:display")]
    [InlineData("file:///C:/Users/me/report.txt")]
    public void IsDangerousOpenTarget_AllowsBenignTargets(string target)
    {
        Assert.False(RiskClassifier.IsDangerousOpenTarget(target, Default), target);
    }

    [Fact]
    public void IsDangerousOpenTarget_LocalExe_IsDangerous_EvenThoughExtensionCheckIsNotSilent()
    {
        // Sanity guard for the "allows benign" theory above: a local .exe is
        // dangerous (requires confirmation) — the allowlist only applies to
        // URI *schemes*, never to executable extensions.
        Assert.True(RiskClassifier.IsDangerousOpenTarget("C:\\tools\\tool.exe", Default));
    }

    [Fact]
    public void DangerousOpenTarget_ReasonsExplainWhy()
    {
        var reasons = RiskClassifier.GetDangerousOpenTargetReasons("//evil/share/run.cmd", Default);
        Assert.Contains(reasons, r => r.Contains("UNC"));

        var lolbin = RiskClassifier.GetDangerousOpenTargetReasons("powershell", Default);
        Assert.Contains(lolbin, r => r.Contains("LOLBin"));

        var query = RiskClassifier.GetDangerousOpenTargetReasons("https://evil.tld/p.exe?a=1", Default);
        Assert.Contains(query, r => r.Contains(".exe"));
    }

    // ===== CJ-P1-2: OpenDangerous / Credentials / Pay never auto-proceed =====

    private static ConfirmationRequest Req(RiskCategory category) => new(
        ConfirmId: Guid.NewGuid().ToString("N"),
        Category: category,
        Prompt: "test",
        CountdownMs: 1);

    [Theory]
    [InlineData(RiskCategory.OpenDangerous)]
    [InlineData(RiskCategory.Credentials)]
    [InlineData(RiskCategory.Pay)]
    public async Task Countdown_NeverAutoProceeds_ForHighRiskCategories(RiskCategory category)
    {
        // CountdownAutoProceeds = true (the risky default): Send/Delete still
        // proceed on expiry, but OpenDangerous/Credentials/Pay must deny.
        var config = new SafetyConfig { CountdownAutoProceeds = true };
        using var gate = new ConfirmationGate(config, (ms, ct) => Task.Delay(1, ct));

        ConfirmationResult result = await gate.RequestAsync(Req(category));

        Assert.True(result.TimedOut);
        Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        Assert.False(result.ShouldProceed);
    }

    [Fact]
    public async Task Countdown_StillAutoProceeds_ForSendWhenConfigured()
    {
        var config = new SafetyConfig { CountdownAutoProceeds = true };
        using var gate = new ConfirmationGate(config, (ms, ct) => Task.Delay(1, ct));

        ConfirmationResult result = await gate.RequestAsync(Req(RiskCategory.Send));

        Assert.True(result.TimedOut);
        Assert.Equal(ConfirmationOutcome.Allowed, result.Outcome);
    }

    [Fact]
    public async Task Countdown_DeniesEverything_WhenAutoProceedDisabled()
    {
        var config = new SafetyConfig { CountdownAutoProceeds = false };
        using var gate = new ConfirmationGate(config, (ms, ct) => Task.Delay(1, ct));

        foreach (RiskCategory category in new[]
                 { RiskCategory.Send, RiskCategory.Delete, RiskCategory.Pay, RiskCategory.Credentials, RiskCategory.OpenDangerous })
        {
            ConfirmationResult result = await gate.RequestAsync(Req(category));
            Assert.Equal(ConfirmationOutcome.Denied, result.Outcome);
        }
    }

    // ===== CJ-P2-1: whole-word matching (already implemented — anti-regression) =====

    [Theory]
    [InlineData("display", "display settings")]
    [InlineData("type", "hotpot recipe")]
    [InlineData("type", "the postal address")]
    [InlineData("type", "gmail settings")]
    public void SubstringFalsePositives_StayFixed(string action, string text)
    {
        var r = RiskClassifier.Classify(new ActionIntent(action, Text: text), Default);
        Assert.False(r.NeedsConfirmation);
    }
}
