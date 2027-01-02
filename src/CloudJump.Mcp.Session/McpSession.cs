using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Actions;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Protocol;
using CloudJump.Safety;
using CloudJump.Uia;

// GEM-P2-1: expose the internal McpSession constructor + McpSessionWiringRecord seam
// to the test project that exercises McpSession (mirrors CloudJump.Brain's pattern).
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CloudJump.Mcp.Server.Tests")]

namespace CloudJump.Mcp.Session;

/// <summary>
/// Test-only observable seam (GEM-P2-1). McpSession records the composition wiring it
/// applies at construction time here so tests can pin that the session mode is passed
/// through to PlannerSession and the session's InputService instance is passed to
/// ActionDispatchExecutor. Supplied via the optional internal constructor parameter;
/// production code (McpSessionManager) never provides one.
/// </summary>
internal sealed class McpSessionWiringRecord
{
    /// <summary>The SessionMode value passed to the PlannerSession constructor.</summary>
    public SessionMode? PlannerMode { get; private set; }

    /// <summary>The executor instance handed to PlannerSession.</summary>
    public IDryRunExecutor? Executor { get; private set; }

    /// <summary>
    /// The InputService instance passed to ActionDispatchExecutor's inputService parameter
    /// (null when the real-executor path was not taken, i.e. DryRun or no adapter).
    /// </summary>
    public InputService? ExecutorInputService { get; private set; }

    internal void Record(SessionMode plannerMode, IDryRunExecutor executor, InputService? executorInputService)
    {
        PlannerMode = plannerMode;
        Executor = executor;
        ExecutorInputService = executorInputService;
    }
}

/// <summary>
/// Represents a running MCP session with safety gate enforcement.
/// </summary>
public sealed class McpSession : IDisposable
{
    private readonly SafetyService _safetyService;
    private readonly PlannerSession _plannerSession;
    private readonly Task<PlannerSessionResult> _executionTask;
    private readonly CancellationTokenSource _cts = new();
    private volatile SessionState _state = SessionState.Starting;
    private PlannerSessionResult? _result;
    private bool _disposed;

    internal McpSession(
        string id,
        string taskText,
        SessionMode mode,
        SafetyConfig safetyConfig,
        IPlannerClient plannerClient,
        PlannerConfig plannerConfig,
        IElementProvider? elementProvider = null,
        IFrameProvider? frameProvider = null,
        IInstantCommandMatcher? instantMatcher = null,
        IUIAutomationAdapter? adapter = null,
        string? replayLogPath = null,
        IRawInputMonitor? rawInputMonitor = null,
        McpSessionWiringRecord? wiringRecord = null,
        IntPtr targetWindow = default)
    {
        Id = id;
        TaskText = taskText;
        Mode = mode;
        CreatedAt = DateTimeOffset.UtcNow;

        // Build the safety composition (same pattern as SafetyComposition in CloudJump.App)
        // InputService reference resolved via lazy closure for circular dependency
        InputService? input = null;

        // SafetyService first: releaseHeldInput resolves `input` lazily via closure
        _safetyService = new SafetyService(
            config: safetyConfig,
            initialMode: mode,
            releaseHeldInput: () => input?.ForceReleaseAll(),
            syntheticInputTag: InputService.DefaultTag,
            rawInputMonitor: rawInputMonitor ?? new Win32RawInputMonitor());

        // Create InputService with SafetyService as the IActionGate
        input = new InputService(
            driver: new RealUIAPatternDriver(),
            sink: new RealInputSink(),
            gate: _safetyService);

        // CJ-P2-16: the previously-constructed CaptureService here was dead weight —
        // nothing ever read from it (only Dispose touched it) — so it is removed.

        // Create element and frame providers
        // For Background mode with adapter: use real executor and element provider
        // For DryRun mode or no adapter: use empty providers and RecordingDryRunExecutor
        IDryRunExecutor executor;
        elementProvider ??= new EmptyElementProvider();
        frameProvider ??= new EmptyFrameProvider();
        InputService? executorInputService = null; // GEM-P2-1: InputService handed to the real executor (wiring record)

        if (mode == SessionMode.Background && adapter != null)
        {
            // CJ-P2-16: resolve the target window ONCE at session start, not per action.
            // When the caller supplied an explicit target (HWND or process name, resolved
            // by McpSessionManager via McpTargetResolver) it is used directly; otherwise
            // the foreground window AT SESSION START is captured. GetForegroundWindow() is
            // deliberately NOT re-called at execution time: mid-task focus changes (e.g.
            // the MCP client itself taking focus) must not silently retarget the session.
            IntPtr hwnd = targetWindow != IntPtr.Zero ? targetWindow : GetForegroundWindow();
            ResolvedTargetWindow = hwnd;

            var elementProviderForReal = new McpElementProvider(adapter, () => hwnd);

            // Direct construction of InputPlanExecutor (public in CloudJump.Brain)
            var innerExecutor = new InputPlanExecutor(
                adapter: adapter,
                input: input,
                rootWindowProvider: () => hwnd);

            // Wrap with ActionDispatchExecutor to handle scroll/open without unfreezing.
            // GEM-P2-1: pass the session's InputService so drag / coordinate-input actions
            // work in Background sessions (previously threw "InputService not configured").
            // snapshotProvider stays unwired: no UiaNode-list provider is in scope here
            // (McpElementProvider exports text, not IReadOnlyList<UiaNode>).
            executor = new ActionDispatchExecutor(
                innerExecutor,
                _safetyService,
                adapter,
                () => hwnd,
                inputService: input);
            executorInputService = input;
            
            // Replace the empty provider with the real one for Background mode
            elementProvider = elementProviderForReal;
        }
        else
        {
            // DryRun mode or not configured for real execution: use recording-only executor
            executor = new RecordingDryRunExecutor();
        }

        // Determine replay log path
        replayLogPath ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudJump",
            "McpReplays",
            $"{id}.jsonl");

        // Ensure directory exists
        Directory.CreateDirectory(Path.GetDirectoryName(replayLogPath)!);

        // Create PlannerSession.
        // GEM-P2-1: thread the session mode through to the planner. Omitting it made the
        // planner default to SessionMode.DryRun even when the session ran in Background,
        // so the planner believed it was in dry-run during live execution.
        _plannerSession = new PlannerSession(
            plannerConfig,
            plannerClient,
            elementProvider,
            frameProvider,
            instantMatcher,
            executor,
            replayLogPath,
            mode);

        // Record the composition wiring for the test-only observable seam (no-op in production).
        wiringRecord?.Record(mode, executor, executorInputService);

        // Start execution
        _executionTask = ExecuteAsync(_cts.Token);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>
    /// Unique session identifier.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// The task text that was requested.
    /// </summary>
    public string TaskText { get; }

    /// <summary>
    /// The session mode (dry-run or background).
    /// </summary>
    public SessionMode Mode { get; }

    /// <summary>
    /// When the session was created.
    /// </summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// CJ-P2-16: the target window resolved ONCE at session start — the caller-supplied
    /// target (HWND or process name) when given, otherwise the foreground window at
    /// session start. Zero for dry-run sessions (no real window targeting).
    /// </summary>
    public IntPtr ResolvedTargetWindow { get; }

    /// <summary>
    /// Current session state.
    /// </summary>
    public SessionState State => _state;

    /// <summary>
    /// The session result if completed.
    /// </summary>
    public PlannerSessionResult? Result => _result;

    /// <summary>
    /// Requests the session to stop via the kill switch or explicit stop.
    /// </summary>
    public void Stop()
    {
        _safetyService.Stop(StopReason.UserCancel);
        _cts.Cancel();
    }

    /// <summary>
    /// Waits for the session to complete.
    /// </summary>
    public async Task<PlannerSessionResult> WaitAsync(CancellationToken cancellationToken = default)
    {
        var completedTask = await Task.WhenAny(_executionTask, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        if (completedTask == _executionTask)
        {
            return await _executionTask.ConfigureAwait(false);
        }
        throw new OperationCanceledException(cancellationToken);
    }

    private async Task<PlannerSessionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            _state = SessionState.Running;

            // Start monitoring for kill switch (this will fail closed if monitor unavailable,
            // but we continue with safety gate in place)
            _safetyService.StartMonitoring();

            // Execute the planner session
            var result = await _plannerSession.RunAsync(TaskText, targetApp: null, _cts.Token).ConfigureAwait(false);

            _result = result;
            _state = result.Status switch
            {
                SessionStatus.Completed => SessionState.Completed,
                SessionStatus.Cancelled => SessionState.Stopped,
                SessionStatus.MaxTurnsExceeded => SessionState.Completed,
                _ => SessionState.Failed
            };

            return _result;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            _state = SessionState.Stopped;
            _result = new PlannerSessionResult
            {
                Status = SessionStatus.Cancelled,
                Error = "Stopped via MCP stop request",
                TotalTurns = 0,
                Actions = Array.Empty<DryRunAction>(),
                ReplayLogPath = string.Empty,
                Telemetry = Array.Empty<TelemetryTickEvent>()
            };
            return _result;
        }
        catch (Exception ex)
        {
            _state = SessionState.Failed;
            _result = new PlannerSessionResult
            {
                Status = SessionStatus.Failed,
                Error = ex.Message,
                TotalTurns = 0,
                Actions = Array.Empty<DryRunAction>(),
                ReplayLogPath = string.Empty,
                Telemetry = Array.Empty<TelemetryTickEvent>()
            };
            return _result;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        _safetyService.StopMonitoring();
        _safetyService.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// Session state for MCP tracking.
/// </summary>
public enum SessionState
{
    Starting,
    Running,
    Completed,
    Stopped,
    Failed
}