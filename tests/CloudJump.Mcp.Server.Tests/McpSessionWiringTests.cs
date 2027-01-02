using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Actions;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Mcp.Session;
using CloudJump.Safety;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// GEM-P2-1 wiring tests for <see cref="McpSession"/>:
/// 1. The session mode must be threaded through to PlannerSession (previously omitted,
///    so the planner silently defaulted to SessionMode.DryRun during Background runs).
/// 2. The session's InputService instance must be passed to ActionDispatchExecutor's
///    inputService parameter (previously omitted, so drag / coordinate-input actions
///    failed with "InputService not configured" in Background sessions).
///
/// Uses the internal McpSessionWiringRecord seam (McpSession.cs exposes internals to
/// this assembly via InternalsVisibleTo) plus the planner replay log as an independent,
/// end-to-end observation of the mode hand-off.
/// </summary>
public sealed class McpSessionWiringTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "cj-mcp-wiring-" + Guid.NewGuid().ToString("N"));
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

    private McpSession CreateSession(
        SessionMode mode,
        IUIAutomationAdapter? adapter = null,
        McpSessionWiringRecord? wiringRecord = null,
        string? replayLogPath = null)
    {
        Directory.CreateDirectory(_tempDir);
        var session = new McpSession(
            id: Guid.NewGuid().ToString("N"),
            taskText: "GEM-P2-1 wiring check",
            mode: mode,
            safetyConfig: new SafetyConfig(),
            plannerClient: new FakeProvider(),
            plannerConfig: PlannerConfig.CreateFake(),
            elementProvider: null,
            frameProvider: null,
            instantMatcher: null,
            adapter: adapter,
            replayLogPath: replayLogPath ?? Path.Combine(_tempDir, "replay-" + Guid.NewGuid().ToString("N") + ".jsonl"),
            rawInputMonitor: new FakeRawInputMonitor(),
            wiringRecord: wiringRecord);
        _sessions.Add(session);
        return session;
    }

    // --- Wiring-record seam tests ------------------------------------------------

    /// <summary>
    /// Background mode with an adapter must take the real-executor path AND hand the
    /// session's InputService to ActionDispatchExecutor, and must pass the session mode
    /// (not the DryRun default) to PlannerSession.
    /// </summary>
    [Fact]
    public void BackgroundSession_WithAdapter_ThreadsModeAndInputServiceIntoComposition()
    {
        var record = new McpSessionWiringRecord();
        var session = CreateSession(
            SessionMode.Background,
            adapter: new FakeUIAutomationAdapter(),
            wiringRecord: record);

        Assert.Equal(SessionMode.Background, session.Mode);
        Assert.Equal(SessionMode.Background, record.PlannerMode);
        Assert.IsType<ActionDispatchExecutor>(record.Executor);
        Assert.NotNull(record.ExecutorInputService);
    }

    /// <summary>
    /// DryRun mode keeps the recording executor and wires no InputService into the
    /// composition; the recorded planner mode must still be the session's own mode.
    /// </summary>
    [Fact]
    public void DryRunSession_RecordsDryRunModeAndNoInputServiceWiring()
    {
        var record = new McpSessionWiringRecord();
        CreateSession(SessionMode.DryRun, wiringRecord: record);

        Assert.Equal(SessionMode.DryRun, record.PlannerMode);
        Assert.IsType<RecordingDryRunExecutor>(record.Executor);
        Assert.Null(record.ExecutorInputService);
    }

    // --- End-to-end observation of the mode hand-off ------------------------------

    /// <summary>
    /// Independent of the seam above: PlannerSession writes its ACTUAL mode into the
    /// replay log's session_start event (lower-cased). A Background MCP session must
    /// therefore produce "mode":"background" — if the mode were omitted from the
    /// PlannerSession constructor, the planner would default to DryRun and report
    /// "dryrun" here.
    /// </summary>
    [Fact]
    public async Task BackgroundSession_PlannerReplayLog_ReportsBackgroundMode()
    {
        var replayPath = Path.Combine(_tempDir, "replay-background.jsonl");
        CreateSession(SessionMode.Background, adapter: new FakeUIAutomationAdapter(), replayLogPath: replayPath);

        JsonElement? startEvent = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (startEvent is null && DateTime.UtcNow < deadline)
        {
            startEvent = TryReadSessionStart(replayPath);
            if (startEvent is null) await Task.Delay(50);
        }

        Assert.NotNull(startEvent);
        var mode = GetPropertyCaseInsensitive(startEvent!.Value, "mode")?.GetString();
        Assert.Equal("background", mode);
    }

    /// <summary>
    /// Scans the replay log for a session_start event. ReplayLogWriter's StreamWriter
    /// holds the file exclusively, so open it with FileShare.ReadWrite to read while
    /// the session is still running. Returns null when the file is not (yet) readable.
    /// </summary>
    private static JsonElement? TryReadSessionStart(string replayPath)
    {
        try
        {
            using var fs = new FileStream(replayPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue; // tolerate a line observed mid-flush
                }

                if (GetPropertyCaseInsensitive(root, "type") is { } type &&
                    type.GetString() == "session_start")
                {
                    return root;
                }
            }
        }
        catch (IOException)
        {
            // Not created yet or momentarily locked; retry on the next poll.
        }
        return null;
    }

    private static JsonElement? GetPropertyCaseInsensitive(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                return prop.Value;
        }
        return null;
    }

    // --- Fakes --------------------------------------------------------------------

    /// <summary>
    /// Fake UI Automation adapter (same shape as the one in RealCloudJumpToolsTests):
    /// returns empty element lists and default values so Background-mode sessions can
    /// be composed without real UI.
    /// </summary>
    private sealed class FakeUIAutomationAdapter : IUIAutomationAdapter
    {
        public IUIElement? GetRootElement(IntPtr windowHandle) => null;

        public IUIElement? GetElementByRuntimeId(int[] runtimeId) => null;

        public bool IsPasswordElement(IUIElement element) => false;

        public Rectangle GetBoundingRectangle(IUIElement element) => new();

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

    /// <summary>
    /// Fake raw input monitor so sessions never install real OS input hooks.
    /// </summary>
    private sealed class FakeRawInputMonitor : IRawInputMonitor
    {
        public bool IsActive { get; private set; }
        public event Action<RawInputEvent>? InputObserved;

        public bool TryStart(out string? error)
        {
            IsActive = true;
            error = null;
            return true;
        }

        public void Stop()
        {
            IsActive = false;
        }

        public void Dispose() { }

        /// <summary>Injects a raw input event (parity with RealCloudJumpToolsTests' fake).</summary>
        public void RaiseEvent(RawInputEvent evt)
        {
            InputObserved?.Invoke(evt);
        }
    }
}