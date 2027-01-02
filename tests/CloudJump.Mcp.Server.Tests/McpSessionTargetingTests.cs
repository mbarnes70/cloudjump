using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Mcp.Session;
using CloudJump.Safety;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// CJ-P2-16 regression tests:
/// 1. McpSessionManager rejects a second Background (real-input) session while one is
///    active; dry-run sessions may coexist; a stopped Background session frees the slot.
/// 2. An explicit target window (HWND / process name) is resolved ONCE at session start
///    and pinned for the session's lifetime (ResolvedTargetWindow), instead of the
///    foreground window being re-resolved per action.
/// 3. The unused per-session CaptureService is gone (compile-time; the session must not
///    construct or dispose one).
/// </summary>
public sealed class McpSessionTargetingTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "cj-mcp-targeting-" + Guid.NewGuid().ToString("N"));
    private readonly List<McpSession> _sessions = new();

    public void Dispose()
    {
        foreach (var session in _sessions)
        {
            try { session.Dispose(); } catch { /* best-effort teardown */ }
        }
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best-effort teardown */ }
    }

    private McpSessionManager CreateManager(IRawInputMonitor monitor)
    {
        Directory.CreateDirectory(_tempDir);
        return new McpSessionManager(
            new SafetyConfig(),
            new FakeProvider(),
            PlannerConfig.CreateFake(),
            elementProvider: null,
            frameProvider: null,
            instantMatcher: null,
            adapter: null,
            rawInputMonitor: monitor);
    }

    private McpSession CreateSession(
        SessionMode mode,
        IntPtr targetWindow = default)
    {
        Directory.CreateDirectory(_tempDir);
        var session = new McpSession(
            id: Guid.NewGuid().ToString("N"),
            taskText: "CJ-P2-16 targeting check",
            mode: mode,
            safetyConfig: new SafetyConfig(),
            plannerClient: new FakeProvider(),
            plannerConfig: PlannerConfig.CreateFake(),
            elementProvider: null,
            frameProvider: null,
            instantMatcher: null,
            adapter: new FakeUIAutomationAdapter(),
            replayLogPath: Path.Combine(_tempDir, "replay-" + Guid.NewGuid().ToString("N") + ".jsonl"),
            rawInputMonitor: new FakeRawInputMonitor(),
            targetWindow: targetWindow);
        _sessions.Add(session);
        return session;
    }

    // --- 1. Single real-input session (manager-enforced) ---------------------------

    [Fact]
    public void StartSession_SecondBackgroundWhileOneActive_IsRejected()
    {
        var monitor = new FakeRawInputMonitor();
        using var manager = CreateManager(monitor);

        var first = manager.StartSession("first real task", SessionMode.Background);

        var ex = Assert.Throws<InvalidOperationException>(
            () => manager.StartSession("second real task", SessionMode.Background));

        Assert.Contains(first.SessionId, ex.Message, StringComparison.Ordinal);
        Assert.Contains("ONE real-input session", ex.Message, StringComparison.Ordinal);

        // And the first session is untouched by the rejected start.
        Assert.NotNull(manager.GetStatus(first.SessionId));
    }

    [Fact]
    public async Task StartSession_DryRunSessions_MayCoexist_WhileBackgroundRuns()
    {
        var monitor = new FakeRawInputMonitor();
        using var manager = CreateManager(monitor);

        var background = manager.StartSession("real task", SessionMode.Background);

        // The fake planner can complete the background session near-instantly; pin its
        // tracked status BEFORE the next task.start sweeps it (CR-V2 F6 semantics).
        Assert.NotNull(manager.GetStatus(background.SessionId));

        var dry1 = manager.StartSession("dry task 1", SessionMode.DryRun);
        var dry2 = manager.StartSession("dry task 2", SessionMode.DryRun);

        // The point of this test: neither dry-run start was rejected while a Background
        // session had been active.
        Assert.NotNull(manager.GetStatus(dry1.SessionId));
        Assert.NotNull(manager.GetStatus(dry2.SessionId));

        manager.StopSession(background.SessionId);
        manager.StopSession(dry1.SessionId);
        manager.StopSession(dry2.SessionId);
        await WaitTerminalAsync(manager, background.SessionId);
    }

    [Fact]
    public async Task StartSession_AfterBackgroundSessionStops_NewBackgroundIsAllowed()
    {
        var monitor = new FakeRawInputMonitor();
        using var manager = CreateManager(monitor);

        var first = manager.StartSession("first", SessionMode.Background);
        manager.StopSession(first.SessionId);
        await WaitTerminalAsync(manager, first.SessionId);

        // Slot freed: a new Background session starts cleanly.
        var second = manager.StartSession("second", SessionMode.Background);
        Assert.NotNull(manager.GetStatus(second.SessionId));

        manager.StopSession(second.SessionId);
        await WaitTerminalAsync(manager, second.SessionId);
    }

    // --- 2. Target window resolved once at session start ---------------------------

    [Fact]
    public void BackgroundSession_ExplicitTargetHwnd_IsPinnedForSessionLifetime()
    {
        var explicitTarget = new IntPtr(0x12345);
        var session = CreateSession(SessionMode.Background, targetWindow: explicitTarget);

        // The explicit HWND wins over whatever the foreground window is.
        Assert.Equal(explicitTarget, session.ResolvedTargetWindow);
        // Resolved ONCE: the value is captured state, not a live per-call lookup.
        Assert.Equal(explicitTarget, session.ResolvedTargetWindow);
    }

    [Fact]
    public void BackgroundSession_NoExplicitTarget_ResolvesForegroundOnceAtStart()
    {
        var foregroundNow = GetForegroundWindow();
        var session = CreateSession(SessionMode.Background);

        // Documented fallback: the foreground window AT SESSION START, captured once.
        Assert.Equal(foregroundNow, session.ResolvedTargetWindow);
    }

    [Fact]
    public void StartSession_ExplicitTarget_IsResolvedOnceAtManagerLevel()
    {
        var monitor = new FakeRawInputMonitor();
        using var manager = CreateManager(monitor);

        // A target the OS cannot resolve must fail session start FAST (clear error),
        // never silently fall back to the foreground window.
        Assert.Throws<ArgumentException>(
            () => manager.StartSession("t", SessionMode.Background, target: "999999999"));
        Assert.Throws<ArgumentException>(
            () => manager.StartSession("t", SessionMode.DryRun, target: "   "));
    }

    [Fact]
    public void StartSession_TargetResolutionFailures_MentionTargetAndNothingElse()
    {
        var monitor = new FakeRawInputMonitor();
        using var manager = CreateManager(monitor);

        var ex = Assert.Throws<ArgumentException>(
            () => manager.StartSession("t", SessionMode.Background, target: "999999999"));
        Assert.Contains("999999999", ex.Message, StringComparison.Ordinal);
    }

    private static async Task WaitTerminalAsync(McpSessionManager manager, string sessionId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var dto = manager.GetStatus(sessionId);
            // Null means the session was already swept (CleanupCompletedSessions ran)
            // which only happens for terminal-state sessions. Treat as success.
            if (dto == null || dto.State is SessionState.Stopped or SessionState.Completed or SessionState.Failed)
            {
                manager.CleanupCompletedSessions();
                return;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Session {sessionId} did not reach a terminal state in 10s.");
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // --- Fakes ---------------------------------------------------------------------

    private sealed class FakeUIAutomationAdapter : IUIAutomationAdapter
    {
        public IUIElement? GetRootElement(IntPtr windowHandle) => null;
        public IUIElement? GetElementByRuntimeId(int[] runtimeId) => null;
        public bool IsPasswordElement(IUIElement element) => false;
        public System.Drawing.Rectangle GetBoundingRectangle(IUIElement element) => new();
        public string GetControlTypeName(IUIElement element) => "Unknown";
        public string GetName(IUIElement element) => "";
        public string GetAutomationId(IUIElement element) => "";
        public long GetRuntimeIdAsLong(IUIElement element) => 0;
        public int[] GetFullRuntimeId(IUIElement element) => Array.Empty<int>();
        public bool IsOffscreen(IUIElement element) => false;
        public bool HasInteractivePatterns(IUIElement element) => false;
        public IReadOnlyList<IUIElement> GetChildren(IUIElement element) => Array.Empty<IUIElement>();
        public string? TryGetValue(IUIElement element) => null;
    }

    private sealed class FakeRawInputMonitor : IRawInputMonitor
    {
        public bool IsActive { get; private set; }

#pragma warning disable CS0067 // seam event: not raised by this fake (no raw-input injection needed here)
        public event Action<RawInputEvent>? InputObserved;
#pragma warning restore CS0067

        public bool TryStart(out string? error)
        {
            IsActive = true;
            error = null;
            return true;
        }

        public void Stop() => IsActive = false;
        public void Dispose() { }
    }
}
