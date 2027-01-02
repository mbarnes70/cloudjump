using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Mcp.Session;

/// <summary>
/// Manages MCP sessions with safety gate enforcement.
/// </summary>
public sealed class McpSessionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, McpSession> _sessions = new();
    private readonly SafetyConfig _safetyConfig;
    private readonly IPlannerClient _plannerClient;
    private readonly PlannerConfig _plannerConfig;
    private readonly IElementProvider? _elementProvider;
    private readonly IFrameProvider? _frameProvider;
    private readonly IInstantCommandMatcher? _instantMatcher;
    private readonly IUIAutomationAdapter? _adapter;
    private readonly IRawInputMonitor? _rawInputMonitor;

    // CJ-P2-16: serializes the single-real-input-session check + session creation so
    // two concurrent task.start calls cannot both pass the check.
    private readonly object _backgroundGate = new();

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpSessionManager"/> class.
    /// </summary>
    /// <param name="safetyConfig">Safety configuration for all sessions.</param>
    /// <param name="plannerClient">Planner client for AI interactions.</param>
    /// <param name="plannerConfig">Planner configuration.</param>
    /// <param name="elementProvider">Optional element provider for real UIA execution. If null, dry-run is used.</param>
    /// <param name="frameProvider">Optional frame provider for capture. If null, empty provider is used.</param>
    /// <param name="instantMatcher">Optional instant command matcher for instant commands.</param>
    /// <param name="adapter">Optional UI Automation adapter for real input execution. When provided with Background mode, enables real action injection through SafetyService.</param>
    /// <param name="rawInputMonitor">Optional raw input monitor for kill-switch detection. If null, Win32RawInputMonitor is used (production).</param>
    public McpSessionManager(
        SafetyConfig safetyConfig,
        IPlannerClient plannerClient,
        PlannerConfig plannerConfig,
        IElementProvider? elementProvider = null,
        IFrameProvider? frameProvider = null,
        IInstantCommandMatcher? instantMatcher = null,
        IUIAutomationAdapter? adapter = null,
        IRawInputMonitor? rawInputMonitor = null)
    {
        _safetyConfig = safetyConfig ?? throw new ArgumentNullException(nameof(safetyConfig));
        _plannerClient = plannerClient ?? throw new ArgumentNullException(nameof(plannerClient));
        _plannerConfig = plannerConfig ?? throw new ArgumentNullException(nameof(plannerConfig));
        _elementProvider = elementProvider;
        _frameProvider = frameProvider;
        _instantMatcher = instantMatcher;
        _adapter = adapter;
        _rawInputMonitor = rawInputMonitor;
    }

    /// <summary>
    /// Starts a new session with the given task text and mode.
    /// </summary>
    /// <param name="taskText">The task to execute.</param>
    /// <param name="mode">Session mode (DryRun or Background). Drive mode is not allowed in v1.0.</param>
    /// <param name="target">
    /// CJ-P2-16: optional explicit target — a decimal HWND or a process name. Resolved
    /// ONCE here (via <see cref="McpTargetResolver"/>) and pinned for the session's
    /// lifetime for element resolution and root-window targeting. When null, the
    /// foreground window at session start is captured once (the session is NOT
    /// re-targeted on every action, and does not follow mid-task focus changes).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The session handle with session ID.</returns>
    /// <exception cref="ArgumentException">Thrown if mode is Drive (not allowed in v1.0) or the target cannot be resolved.</exception>
    /// <exception cref="InvalidOperationException">
    /// CJ-P2-16: thrown when a second Background (real-input) session is requested while
    /// one is already active — only ONE real-input session may drive the desktop at a
    /// time. Dry-run sessions may run concurrently and are never rejected.
    /// </exception>
    public SessionHandle StartSession(
        string taskText,
        SessionMode mode,
        string? target = null,
        CancellationToken cancellationToken = default)
    {
        if (mode == SessionMode.Drive)
        {
            throw new ArgumentException("Drive mode is not supported over MCP in v1.0 (safety boundary). Use DryRun or Background mode.", nameof(mode));
        }

        // CR-V2 F6: reclaim sessions from earlier runs so the tracking dictionary cannot
        // grow unboundedly in a long-lived host process. Sweeping here (at the next
        // task.start) instead of at completion keeps a just-finished session's result
        // pollable via task.status until then — cleanup-on-completion would delete results
        // before any client could read them. CleanupCompletedSessions disposes each swept
        // session, releasing its handles.
        CleanupCompletedSessions();

        // CJ-P2-16: resolve the caller-supplied target ONCE, at session start (fail fast
        // with a clear error rather than silently targeting the foreground window).
        IntPtr targetHwnd = target is not null ? McpTargetResolver.Resolve(target) : IntPtr.Zero;

        var sessionId = GenerateSessionId();

        // CJ-P2-16: single-real-input-session enforcement lives in the manager (not the
        // session): a second Background session while one is active is rejected. The
        // check + creation are serialized so two concurrent task.start calls cannot both
        // pass. Dry-run sessions may coexist freely.
        McpSession session;
        lock (_backgroundGate)
        {
            if (mode == SessionMode.Background)
            {
                foreach (var kvp in _sessions)
                {
                    if (kvp.Value.Mode == SessionMode.Background &&
                        kvp.Value.State is not (SessionState.Completed or SessionState.Stopped or SessionState.Failed))
                    {
                        throw new InvalidOperationException(
                            $"An active Background (real-input) session '{kvp.Key}' is already running. " +
                            "Only ONE real-input session may drive the desktop at a time — stop it with task.stop " +
                            "or wait for it to finish. Dry-run sessions may run concurrently.");
                    }
                }
            }

            session = new McpSession(
                sessionId,
                taskText,
                mode,
                _safetyConfig,
                _plannerClient,
                _plannerConfig,
                _elementProvider,
                _frameProvider,
                _instantMatcher,
                adapter: _adapter,
                replayLogPath: null,
                rawInputMonitor: _rawInputMonitor,
                targetWindow: targetHwnd);
        }

        _sessions[sessionId] = session;

        // Fire and forget - the session runs in the background
        _ = Task.Run(async () =>
        {
            try
            {
                await session.WaitAsync().ConfigureAwait(false);
            }
            catch
            {
                // Session completed or failed - it will be cleaned up by GetSessionStatusAsync
            }
        }, cancellationToken);

        return new SessionHandle(sessionId, taskText, mode);
    }

    private static string GenerateSessionId()
    {
        Span<byte> buffer = stackalloc byte[8];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToHexString(buffer).ToLowerInvariant();
    }

    private static string SerializeParameters(JsonObject? parameters) =>
        parameters is null ? "{}" : parameters.ToJsonString();

    /// <summary>
    /// Gets the status of a session by ID.
    /// </summary>
    /// <param name="sessionId">The session ID.</param>
    /// <returns>The session status if found, null otherwise.</returns>
    public SessionStatusDto? GetStatus(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            return new SessionStatusDto(
                session.Id,
                session.TaskText,
                session.Mode,
                session.State,
                session.CreatedAt,
                session.Result is not null ? new ResultDto(
                    session.Result.Status,
                    session.Result.Error,
                    session.Result.TotalTurns,
                    session.Result.Actions.Select(a => new ActionDto(
                        a.TurnNumber,
                        a.ActionType,
                        SerializeParameters(a.Parameters),
                        a.ElementRef,
                        a.TimestampMs,
                        a.CallId)).ToArray(),
                    session.Result.ReplayLogPath,
                    session.Result.Telemetry.Select(t => JsonSerializer.Serialize(t)).ToArray()
                ) : null
            );
        }
        return null;
    }

    /// <summary>
    /// Lists all active sessions.
    /// </summary>
    /// <returns>List of session statuses.</returns>
    public SessionListDto ListSessions()
    {
        var sessions = _sessions.Select(kvp => new SessionStatusDto(
            kvp.Value.Id,
            kvp.Value.TaskText,
            kvp.Value.Mode,
            kvp.Value.State,
            kvp.Value.CreatedAt,
            kvp.Value.Result is not null ? new ResultDto(
                kvp.Value.Result.Status,
                kvp.Value.Result.Error,
                kvp.Value.Result.TotalTurns,
                kvp.Value.Result.Actions.Select(a => new ActionDto(
                    a.TurnNumber,
                    a.ActionType,
                    SerializeParameters(a.Parameters),
                    a.ElementRef,
                    a.TimestampMs,
                    a.CallId)).ToArray(),
                kvp.Value.Result.ReplayLogPath,
                kvp.Value.Result.Telemetry.Select(t => JsonSerializer.Serialize(t)).ToArray()
            ) : null
        )).ToArray();

        return new SessionListDto(sessions);
    }

    /// <summary>
    /// Stops a session by ID.
    /// </summary>
    /// <param name="sessionId">The session ID.</param>
    /// <returns>True if the session was found and stopped, false otherwise.</returns>
    public bool StopSession(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            session.Stop();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Removes completed sessions from the tracking dictionary.
    /// </summary>
    public void CleanupCompletedSessions()
    {
        var toRemove = _sessions
            .Where(kvp => kvp.Value.State is SessionState.Completed or SessionState.Stopped or SessionState.Failed)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var id in toRemove)
        {
            if (_sessions.TryRemove(id, out var session))
            {
                session.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();
    }
}

/// <summary>
/// Handle to a started session (returned by task.start).
/// </summary>
public sealed record SessionHandle(
    string SessionId,
    string TaskText,
    SessionMode Mode);

/// <summary>
/// Session status response DTO for MCP tools.
/// </summary>
public sealed record SessionStatusDto(
    string SessionId,
    string TaskText,
    SessionMode Mode,
    SessionState State,
    DateTimeOffset CreatedAt,
    ResultDto? Result);

/// <summary>
/// Session list response DTO for MCP tools.
/// </summary>
public sealed record SessionListDto(SessionStatusDto[] Sessions);

/// <summary>
/// Planner session result DTO for MCP tools.
/// </summary>
public sealed record ResultDto(
    SessionStatus Status,
    string? Error,
    int TotalTurns,
    ActionDto[] Actions,
    string ReplayLogPath,
    string[] Telemetry);

/// <summary>
/// Action DTO for MCP tools.
/// </summary>
public sealed record ActionDto(
    int TurnNumber,
    string ActionType,
    string Parameters,
    string? ElementRef,
    long TimestampMs,
    string CallId);