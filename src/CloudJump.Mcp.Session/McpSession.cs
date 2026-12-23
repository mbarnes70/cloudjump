using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Actions;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Capture;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Protocol;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Mcp.Session;

/// <summary>
/// Represents a running MCP session with safety gate enforcement.
/// </summary>
public sealed class McpSession : IDisposable
{
    private readonly SafetyService _safetyService;
    private readonly CaptureService _captureService;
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
        IRawInputMonitor? rawInputMonitor = null)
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

        // Create CaptureService with the safe default policy
        var capturePolicy = new ExcludeListCapturePolicy(Array.Empty<string>());
        _captureService = new CaptureService(capturePolicy);

        // Create element and frame providers
        // For Background mode with adapter: use real executor and element provider
        // For DryRun mode or no adapter: use empty providers and RecordingDryRunExecutor
        IDryRunExecutor executor;
        elementProvider ??= new EmptyElementProvider();
        frameProvider ??= new EmptyFrameProvider();

        if (mode == SessionMode.Background && adapter != null)
        {
            // Background mode with real adapter: create real element provider and executor
            // Use GetForegroundWindow as the target for element resolution
            var elementProviderForReal = new McpElementProvider(adapter, () => GetForegroundWindow());
            
            // Direct construction of InputPlanExecutor (public in CloudJump.Brain)
            var innerExecutor = new InputPlanExecutor(
                adapter: adapter,
                input: input,
                rootWindowProvider: () => GetForegroundWindow());
            
            // Wrap with ActionDispatchExecutor to handle scroll/open without unfreezing
            executor = new ActionDispatchExecutor(innerExecutor, _safetyService, adapter, () => GetForegroundWindow());
            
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

        // Create PlannerSession
        _plannerSession = new PlannerSession(
            plannerConfig,
            plannerClient,
            elementProvider,
            frameProvider,
            instantMatcher,
            executor,
            replayLogPath);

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
        _captureService.Dispose();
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