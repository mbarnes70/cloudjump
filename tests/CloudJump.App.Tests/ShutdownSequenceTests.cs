// FB-9 / T6a: headless unit tests for the deterministic clean-exit shutdown
// sequence (CloudJump.App.ShutdownSequence). All steps are injected delegates —
// no window, no process spawn, no VM. Covers: step ordering, idempotency,
// cancellation observed, running-task join + timeout, faulted-task observation,
// voice-disposal failure containment, and exit-always-called guarantees.
namespace CloudJump.App.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App;
using Xunit;

public sealed class ShutdownSequenceTests
{
    private sealed class Recorder
    {
        public List<string> Events { get; } = new();
        private readonly object _gate = new();
        public void Add(string e) { lock (_gate) Events.Add(e); }
        public string[] Core() { lock (_gate) return Events.Where(e => !e.StartsWith("log:")).ToArray(); }
        public string[] Logs() { lock (_gate) return Events.Where(e => e.StartsWith("log:")).Select(e => e[4..]).ToArray(); }
    }

    private static ShutdownSequence Build(
        Recorder r,
        CancellationTokenSource? cts = null,
        Task? runningTask = null,
        Func<Task>? disposeVoice = null,
        int timeoutMs = 200)
    {
        return new ShutdownSequence(
            cts: cts,
            runningTask: runningTask,
            disposeVoice: disposeVoice ?? (() => { r.Add("voice"); return Task.CompletedTask; }),
            stopFrameProvider: () => r.Add("frame"),
            disposeCompositionAndOverlay: () => r.Add("composition"),
            disposeRealSessionFactory: () => r.Add("session"),
            stopUpdateCheck: () => r.Add("update"),
            exit: () => r.Add("exit"),
            log: msg => r.Add("log:" + msg),
            timeoutMs: timeoutMs);
    }

    [Fact]
    public async Task ExecuteAsync_CancelsCts_RunsAllStepsInOrder_AndExits()
    {
        var r = new Recorder();
        using var cts = new CancellationTokenSource();
        await Build(r, cts).ExecuteAsync();

        Assert.True(cts.IsCancellationRequested, "shutdown must cancel the background-loop CTS");
        Assert.Equal(
            new[] { "voice", "frame", "composition", "session", "update", "exit" },
            r.Core());
    }

    [Fact]
    public async Task ExecuteAsync_SecondCall_IsNoOp()
    {
        var r = new Recorder();
        var seq = Build(r);
        await seq.ExecuteAsync();
        await seq.ExecuteAsync();
        await seq.ExecuteAsync();

        Assert.Equal(1, r.Core().Count(e => e == "exit"));
        Assert.Equal(1, r.Core().Count(e => e == "voice"));
        Assert.Equal(6, r.Core().Length); // exactly one full pass
    }

    [Fact]
    public async Task ExecuteAsync_JoinsCompletedRunningTask()
    {
        var r = new Recorder();
        await Build(r, runningTask: Task.CompletedTask).ExecuteAsync();

        Assert.Contains(r.Logs(), l => l.Contains("joined"));
        Assert.Equal("exit", r.Core().Last());
    }

    [Fact]
    public async Task ExecuteAsync_HangingRunningTask_TimesOut_StillExits()
    {
        var r = new Recorder();
        var never = new TaskCompletionSource<bool>();
        await Build(r, runningTask: never.Task, timeoutMs: 50).ExecuteAsync();

        Assert.Contains(r.Logs(), l => l.Contains("timed out"));
        Assert.Equal("exit", r.Core().Last());
        Assert.Equal(new[] { "voice", "frame", "composition", "session", "update", "exit" }, r.Core());
    }

    [Fact]
    public async Task ExecuteAsync_FaultedRunningTask_ObservedAndContained()
    {
        var r = new Recorder();
        var faulted = Task.FromException(new InvalidOperationException("boom"));
        await Build(r, runningTask: faulted).ExecuteAsync();

        Assert.Contains(r.Logs(), l => l.Contains("faulted") && l.Contains("boom"));
        Assert.Equal("exit", r.Core().Last());
    }

    [Fact]
    public async Task ExecuteAsync_VoiceDisposalFaulted_Contained_StillExits()
    {
        var r = new Recorder();
        var seq = Build(r, disposeVoice: () => Task.FromException(new InvalidOperationException("mic boom")));
        await seq.ExecuteAsync();

        Assert.Contains(r.Logs(), l => l.Contains("voice disposal failed") && l.Contains("mic boom"));
        Assert.Equal("exit", r.Core().Last());
    }

    [Fact]
    public async Task ExecuteAsync_VoiceDisposalThrowsSync_Contained_StillExits()
    {
        var r = new Recorder();
        var seq = Build(r, disposeVoice: () => throw new InvalidOperationException("sync boom"));
        await seq.ExecuteAsync();

        Assert.Contains(r.Logs(), l => l.Contains("voice disposal error") && l.Contains("sync boom"));
        Assert.Equal("exit", r.Core().Last());
    }

    [Fact]
    public async Task ExecuteAsync_NullCtsAndNullRunningTask_DoesNotThrow()
    {
        var r = new Recorder();
        await Build(r, cts: null, runningTask: null).ExecuteAsync();

        Assert.Equal(new[] { "voice", "frame", "composition", "session", "update", "exit" }, r.Core());
    }

    [Fact]
    public async Task ExecuteAsync_VoiceDisposalHangs_TimesOut_StillExits()
    {
        var r = new Recorder();
        var voiceHang = new TaskCompletionSource<bool>();
        var seq = Build(r, disposeVoice: () => voiceHang.Task, timeoutMs: 50);
        await seq.ExecuteAsync();

        Assert.Equal("exit", r.Core().Last());
    }

    [Fact]
    public async Task ExecuteAsync_RunningTaskFaultsAfterTimeout_ExceptionObserved()
    {
        // The QA finding: a running task that faults AFTER the join timeout must
        // have its exception observed (via the fault-only continuation registered
        // up front) — it must never surface as an unobserved-task-exception.
        var r = new Recorder();
        var lateFault = Task.Run(async () =>
        {
            await Task.Delay(200);
            throw new InvalidOperationException("late boom");
        });
        var seq = Build(r, runningTask: lateFault, timeoutMs: 20);
        await seq.ExecuteAsync();

        Assert.Contains(r.Logs(), l => l.Contains("timed out"));
        Assert.Equal("exit", r.Core().Last());
        // The continuation fires on the thread pool after the fault lands; give
        // it ample time.
        await Task.Delay(1000);
        Assert.Contains(r.Logs(), l => l.Contains("faulted") && l.Contains("late boom"));
    }

    [Fact]
    public async Task ExecuteAsync_VoiceDisposalFaultsAfterTimeout_ExceptionObserved()
    {
        // Same guarantee for the voice-disposal task: a fault that lands after
        // the bounded join must be observed, not unobserved.
        var r = new Recorder();
        var seq = Build(r,
            disposeVoice: () => Task.Run(async () =>
            {
                await Task.Delay(200);
                throw new InvalidOperationException("late mic boom");
            }),
            timeoutMs: 20);
        await seq.ExecuteAsync();

        Assert.Equal("exit", r.Core().Last());
        await Task.Delay(1000);
        Assert.Contains(r.Logs(), l => l.Contains("voice disposal faulted") && l.Contains("late mic boom"));
    }
}
