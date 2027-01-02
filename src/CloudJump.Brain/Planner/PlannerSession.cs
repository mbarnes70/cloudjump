using System.Text.Json;
using System.Text.Json.Nodes;
using CloudJump.InstantCmds;
using CloudJump.Core.Settings;

namespace CloudJump.Brain.Planner;

/// <summary>Result of a planner session.</summary>
public sealed record PlannerSessionResult
{
    public required SessionStatus Status { get; init; }
    public required string? Error { get; init; }
    public required int TotalTurns { get; init; }
    public required IReadOnlyList<DryRunAction> Actions { get; init; }
    public required string ReplayLogPath { get; init; }
    public required IReadOnlyList<TelemetryTickEvent> Telemetry { get; init; }
}

/// <summary>
/// One planner session (one task). Implements the PlannerLoop (Phase 1 of DESIGN.md §6.6).
/// </summary>
public sealed class PlannerSession
{
    private readonly PlannerConfig _config;
    private readonly IPlannerClient _client;
    private readonly IElementProvider _elementProvider;
    private readonly IFrameProvider _frameProvider;
    private readonly IInstantCommandMatcher? _instantMatcher;
    private readonly IDryRunExecutor _executor;
    private readonly ReplayLogWriter _replayWriter;
    private readonly string _replayLogPath;
    private readonly SessionMode _mode;

    private readonly List<ChatMessage> _messages = [];
    private readonly List<DryRunAction> _actions = [];
    private readonly List<TelemetryTickEvent> _telemetry = [];
    private int _turnNumber = 0;

    /// <summary>CJ-P1-4: bound on consecutive failed actions before the session gives up.</summary>
    internal const int MaxConsecutiveActionErrors = 3;

    /// <summary>CJ-P1-4: bound on consecutive replies with no usable action before giving up.</summary>
    internal const int MaxUnparseableReplies = 3;

    private int _consecutiveActionErrors = 0;
    private int _consecutiveUnparseableReplies = 0;

    public PlannerSession(PlannerConfig config, IPlannerClient client, IElementProvider elementProvider, IFrameProvider frameProvider, IInstantCommandMatcher? instantMatcher, IDryRunExecutor executor, string replayLogPath, SessionMode mode = SessionMode.DryRun)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _elementProvider = elementProvider ?? throw new ArgumentNullException(nameof(elementProvider));
        _frameProvider = frameProvider ?? throw new ArgumentNullException(nameof(frameProvider));
        _instantMatcher = instantMatcher;
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _replayLogPath = replayLogPath;
        _mode = mode;
        _replayWriter = new ReplayLogWriter(replayLogPath);
    }

    public async Task<PlannerSessionResult> RunAsync(string taskText, string? targetApp = null, CancellationToken ct = default)
    {
        var modeString = _mode.ToString().ToLowerInvariant();
        // CR-V2 F10: resolve the model via ProviderString.Parse (full remainder after
        // "vendor:") — Split(':')[1] truncated "openai-compatible:http://host/v1" to "http".
        var startEvent = new SessionStartEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = 0, TaskText = taskText, Mode = modeString, Provider = _config.Provider, Model = ResolveModel(), MaxTurns = _config.MaxTurns };

        SessionStatus finalStatus = SessionStatus.Failed;
        string? finalError = null;
        var recentSummaries = new List<string>();

        try
        {
            // CR-V2 F1: the start-event write lives INSIDE the try so a session cancelled
            // before or during startup still reaches the finally block — session_end is
            // always recorded and the replay writer is always disposed on every path.
            await _replayWriter.WriteAsync(startEvent, ct);

            // Initialize with system prompt (mode-aware)
            var systemMsg = ChatMessage.System(PlannerPrompts.BuildSystemPrompt(_mode));
            _messages.Add(systemMsg);

            while (_turnNumber < _config.MaxTurns)
            {
                _turnNumber++;
                ct.ThrowIfCancellationRequested();

                var result = await RunTurnAsync(taskText, targetApp, _turnNumber, recentSummaries, ct);
                if (result.IsDone)
                {
                    finalStatus = result.Success ? SessionStatus.Completed : SessionStatus.Failed;
                    finalError = result.Success ? null : result.Summary;
                    break;
                }
            }

            if (_turnNumber >= _config.MaxTurns && finalStatus == SessionStatus.Failed)
            {
                finalStatus = SessionStatus.MaxTurnsExceeded;
                finalError = $"Max turns ({_config.MaxTurns}) exceeded";
            }
        }
        catch (OperationCanceledException)
        {
            finalStatus = SessionStatus.Cancelled;
            finalError = "Session cancelled";
        }
        catch (Exception ex)
        {
            finalStatus = SessionStatus.Failed;
            finalError = ex.Message;
        }
        finally
        {
            var endEvent = new SessionEndEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = _turnNumber, Status = finalStatus, Error = finalError, TotalTurns = _turnNumber };
            try
            {
                // CR-V2 F1: write the terminal event with a NON-cancelled token — a cancelled
                // session must still record session_end. The old code passed ct, so cancel made
                // this write throw, skipping session_end AND leaking the replay file handle.
                await _replayWriter.WriteAsync(endEvent, CancellationToken.None);
            }
            catch (ObjectDisposedException)
            {
                // Writer already disposed (e.g. RunAsync invoked twice on one session);
                // nothing more to record.
            }
            finally
            {
                _replayWriter.Dispose();
            }
        }

        return new PlannerSessionResult { Status = finalStatus, Error = finalError, TotalTurns = _turnNumber, Actions = _actions.AsReadOnly(), ReplayLogPath = _replayLogPath, Telemetry = _telemetry.AsReadOnly() };
    }

    /// <summary>
    /// CR-V2 F10: resolve the model ID the same way the provider layer does — via
    /// ProviderString.Parse, which takes the full remainder after "vendor:". The old inline
    /// Split(':')[1] truncated at the first colon ("openai-compatible:http://host/v1" → "http").
    /// </summary>
    private string ResolveModel() => _config.ModelOverride ?? ProviderString.Parse(_config.Provider).Model;

    private async Task<(bool IsDone, bool Success, string? Summary)> RunTurnAsync(string taskText, string? targetApp, int turnNum, List<string> recentSummaries, CancellationToken ct)
    {
        // Instant-command short-circuit (§6.8): check BEFORE any model call
        if (_instantMatcher != null && turnNum == 1 && _instantMatcher.TryMatch(taskText, out var instantCmd))
        {
            var callId = $"instant_{Guid.NewGuid():N}";
            var icEnqueue = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var icStart = icEnqueue;
            var icLastToken = icEnqueue;

            var (toolName, argsJson, elementRef) = MapInstantCommand(instantCmd!);
            var args = (JsonObject?)JsonObject.Parse(argsJson) ?? new JsonObject();

            // Write events
            var icDispatch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await _replayWriter.WriteAsync(new ToolCallEvent { TimestampMs = icDispatch, TurnNumber = turnNum, CallId = callId, ToolName = toolName, ArgumentsJson = argsJson }, ct);

            // CJ-P1-3/CJ-P1-4: an instant command that cannot execute (empty tree,
            // vetoed, stale element) ends the session with a clean failure summary —
            // never an unhandled exception past the session boundary.
            DryRunAction action;
            try
            {
                action = await _executor.ExecuteAsync(turnNum, callId, toolName, args, elementRef, ct);
            }
            catch (PlanExecutionException pex)
            {
                var failSummary = $"Instant command failed: {pex.Reason}";
                await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                return (IsDone: true, Success: false, Summary: failSummary);
            }
            _actions.Add(action);

            await _replayWriter.WriteAsync(new DryRunActionEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, CallId = callId, ActionType = toolName, ArgumentsJson = argsJson, ElementRef = elementRef }, ct);

            var icComplete = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var tick = new TelemetryTickEvent { TimestampMs = icComplete, TurnNumber = turnNum, CallId = callId, EnqueueMs = icEnqueue, StartMs = icStart, FirstTokenMs = 0, LastTokenMs = icLastToken, DispatchMs = icDispatch, CompleteMs = icComplete };
            _telemetry.Add(tick);
            await _replayWriter.WriteAsync(tick, ct);

            recentSummaries.Add($"{toolName} (instant)");
            if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);

            // The instant command already handled the whole task: end the session now
            // (no further model turns). Write the DoneEvent so the replay log is complete.
            var icSummary = $"Instant command executed: {toolName}";
            await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = icSummary, Success = true }, ct);
            return (IsDone: true, Success: true, Summary: icSummary);
        }

        // Build turn
        var elementList = await _elementProvider.GetElementListAsync(ct);
        var modeString = _mode.ToString().ToLowerInvariant();
        var userPrompt = PlannerPrompts.BuildUserPrompt(taskText, modeString, elementList, recentSummaries, targetApp);

        // CJ-P0-2 fix 3: the history must stay in chronological order. The old code
        // REPLACED the previous user message in place (FindLastIndex), so the newest UI
        // state sat before the prior turns' assistant/tool messages — real servers then
        // rejected the history ("Cannot have 2 or more assistant messages at the end of
        // the list") or mis-paired tool results. Append a NEW user message per turn.
        // Only the LATEST user message keeps a screenshot: strip images from older ones
        // so history doesn't accumulate multi-MB frames.
        for (int i = 0; i < _messages.Count; i++)
        {
            var m = _messages[i];
            if (m.Role == MessageRole.User && m.ImageDataUri is not null)
            {
                _messages[i] = ChatMessage.User(m.Content);
            }
        }

        // FIX #3: Wire up vision - get frame if frame provider supports it
        string? frameDataUri = null;
        try
        {
            var frameResult = await _frameProvider.GetLatestFrameAsync(ct);
            if (frameResult != null)
            {
                frameDataUri = frameResult;
            }
        }
        catch
        {
            // Frame capture failed - continue without vision
            // The frameProvider implementation may not support vision
        }

        _messages.Add(ChatMessage.User(userPrompt, frameDataUri));

        var request = new PlannerRequest(_messages, ResolveModel(), _config.GetEffectiveReasoningEffort(), _config.Temperature, _config.MaxTokens, PlannerTools.GetAll());

        // Write turn request event (abbreviated prompt for log safety)
        var requestEvent = new TurnRequestEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Model = request.Model, ReasoningEffort = request.ReasoningEffort, Temperature = request.Temperature, MaxTokens = request.MaxTokens, MessageCount = request.Messages.Count, UserPromptPreview = userPrompt[..Math.Min(200, userPrompt.Length)] + "..." };
        await _replayWriter.WriteAsync(requestEvent, ct);

        // Telemetry: record enqueue time
        var tEnqueue = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Call provider
        PlannerResponse response;
        try
        {
            response = await _client.CompleteAsync(request, ct);
        }
        catch (Exception ex)
        {
            // Provider error ends session with Failed — error recorded, never thrown past session boundary
            var tDispatch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = tDispatch, TurnNumber = turnNum, Summary = $"Provider error: {ex.Message}", Success = false }, ct);
            return (IsDone: true, Success: false, Summary: ex.Message);
        }
        var tLastToken = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // CJ-P0-2 fix 1: record the assistant turn WITH its tool_calls (even when the
        // content is empty — the normal shape for tool calls). This is what lets the
        // server pair the following role=tool results, and what stopped the
        // "2 or more assistant messages at the end" 400.
        if (response.ToolCalls is { Count: > 0 })
            _messages.Add(ChatMessage.AssistantWithToolCalls(response.Content, response.ToolCalls));
        else if (!string.IsNullOrEmpty(response.Content))
            _messages.Add(ChatMessage.Assistant(response.Content));

        // Process tool calls
        if (response.ToolCalls?.Count > 0)
        {
            foreach (var tc in response.ToolCalls)
            {
                var tDispatch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                // Write tool call event
                await _replayWriter.WriteAsync(new ToolCallEvent { TimestampMs = tDispatch, TurnNumber = turnNum, CallId = tc.Id, ToolName = tc.Name, ArgumentsJson = tc.JsonArguments }, ct);

                // Parse arguments for element extraction
                JsonObject? args = null;
                string? elementRef = null;
                try { args = (JsonObject?)JsonObject.Parse(tc.JsonArguments); } catch { }
                if (tc.Name == "click" || tc.Name == "type" || tc.Name == "scroll" || tc.Name == "inspect") { if (args != null) elementRef = args["element"]?.ToString(); }
                else if (tc.Name == "drag") { if (args != null) elementRef = args["from"]?.ToString(); }

                // CJ-P1-4: a failed action is returned to the model as the tool result
                // ("error: ...") so it can retry with a corrected call — one failed step
                // no longer kills the whole session. Bounded by consecutive-failure limit;
                // safety vetoes / user declines still end the session immediately.
                string resultText;
                var tComplete = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                try
                {
                    var action = await _executor.ExecuteAsync(turnNum, tc.Id, tc.Name, args ?? new JsonObject(), elementRef, ct);
                    _actions.Add(action);
                    resultText = $"ok: {tc.Name} executed (mode={modeString})";
                    _consecutiveActionErrors = 0;
                }
                catch (PlanExecutionException pex)
                {
                    // The executor records the failed attempt in its own log; mirror a
                    // failed action into the session's action list for the replay log.
                    _actions.Add(new DryRunAction
                    {
                        TurnNumber = turnNum,
                        ActionType = tc.Name,
                        Parameters = args ?? new JsonObject(),
                        ElementRef = elementRef,
                        TimestampMs = tComplete,
                        CallId = tc.Id,
                    });
                    resultText = $"error: {pex.Reason}";
                    _consecutiveActionErrors++;

                    if (IsTerminalExecutionError(pex.Reason))
                    {
                        var failSummary = $"Session stopped: {pex.Reason}";
                        await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                        return (IsDone: true, Success: false, Summary: failSummary);
                    }
                }

                // Write dry-run action event
                await _replayWriter.WriteAsync(new DryRunActionEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, CallId = tc.Id, ActionType = tc.Name, ArgumentsJson = tc.JsonArguments, ElementRef = elementRef }, ct);

                // Record telemetry tick
                var tStart = tEnqueue; // Non-streaming: start = enqueue
                var tick = new TelemetryTickEvent { TimestampMs = tComplete, TurnNumber = turnNum, CallId = tc.Id, EnqueueMs = tEnqueue, StartMs = tStart, FirstTokenMs = 0, LastTokenMs = tLastToken, DispatchMs = tDispatch, CompleteMs = tComplete };
                _telemetry.Add(tick);
                await _replayWriter.WriteAsync(tick, ct);

                // Handle 'done' tool
                if (tc.Name == "done" && args != null)
                {
                    var summary = args["summary"]?.ToString() ?? "";
                    // CJ-P2-15: lenient parse — models send success as bool, "true"/"false"
                    // strings or 1/0 numbers; GetValue<bool>() threw on the string forms.
                    var success = ParseLenientBool(args["success"]);

                    // CJ-P0-2: pair the result with the tool_call_id even on the final call.
                    _messages.Add(ChatMessage.ToolResult(tc.Id, resultText));

                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = summary, Success = success }, ct);

                    recentSummaries.Add($"done: {summary}");
                    if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);

                    return (IsDone: true, Success: success, Summary: summary);
                }

                // CJ-P1-4: bound the retry loop — after too many consecutive failed
                // actions the model is clearly stuck; end the session instead of
                // burning turns (or letting a failed action loop forever).
                if (_consecutiveActionErrors >= MaxConsecutiveActionErrors)
                {
                    var failSummary = $"Aborting after {MaxConsecutiveActionErrors} consecutive failed actions (last: {resultText})";
                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                    return (IsDone: true, Success: false, Summary: failSummary);
                }

                recentSummaries.Add($"{tc.Name} → {(resultText.StartsWith("ok") ? "ok" : "error")}");
                if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);

                // CJ-P0-2 fix 2: the tool result carries tool_call_id AND the real
                // outcome (ok / error reason) — never the opaque "Action X recorded".
                _messages.Add(ChatMessage.ToolResult(tc.Id, resultText));
            }
        }
        else if (!string.IsNullOrEmpty(response.Content))
        {
            // Try line-mode fallback parser
            var parsed = LineModeParser.Parse(response.Content);
            if (parsed.HasValue)
            {
                var (toolName, args, elementRef) = parsed.Value;
                var callId = $"line_{Guid.NewGuid():N}";
                var argsJson = args.ToJsonString();

                var lDispatch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await _replayWriter.WriteAsync(new ToolCallEvent { TimestampMs = lDispatch, TurnNumber = turnNum, CallId = callId, ToolName = toolName, ArgumentsJson = argsJson }, ct);

                // CJ-P1-4 (line-mode path): same error-recovery contract as tool calls.
                // NOTE: the assistant turn here carries NO tool_calls, so appending a
                // role=tool message would violate the OpenAI protocol on strict servers.
                // The outcome goes into recentSummaries (folded into the next user
                // prompt) instead of a role=tool message.
                string resultText;
                var lComplete = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                try
                {
                    var action = await _executor.ExecuteAsync(turnNum, callId, toolName, args, elementRef, ct);
                    _actions.Add(action);
                    resultText = $"ok: {toolName} executed (line-mode, mode={modeString})";
                    _consecutiveActionErrors = 0;
                }
                catch (PlanExecutionException pex)
                {
                    _actions.Add(new DryRunAction
                    {
                        TurnNumber = turnNum,
                        ActionType = toolName,
                        Parameters = args,
                        ElementRef = elementRef,
                        TimestampMs = lComplete,
                        CallId = callId,
                    });
                    resultText = $"error: {pex.Reason}";
                    _consecutiveActionErrors++;

                    if (IsTerminalExecutionError(pex.Reason))
                    {
                        var failSummary = $"Session stopped: {pex.Reason}";
                        await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                        return (IsDone: true, Success: false, Summary: failSummary);
                    }
                }

                await _replayWriter.WriteAsync(new DryRunActionEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, CallId = callId, ActionType = toolName, ArgumentsJson = argsJson, ElementRef = elementRef }, ct);

                var lEnqueue = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var lLastToken = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var tick = new TelemetryTickEvent { TimestampMs = lComplete, TurnNumber = turnNum, CallId = callId, EnqueueMs = lEnqueue, StartMs = lEnqueue, FirstTokenMs = 0, LastTokenMs = lLastToken, DispatchMs = lDispatch, CompleteMs = lComplete };
                _telemetry.Add(tick);
                await _replayWriter.WriteAsync(tick, ct);

                if (toolName == "done")
                {
                    var summary = args["summary"]?.ToString() ?? "";
                    // CJ-P2-15: lenient parse (see ParseLenientBool) — same wire-form
                    // tolerance as the tool-call path.
                    var success = ParseLenientBool(args["success"]);
                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = summary, Success = success }, ct);
                    recentSummaries.Add($"done: {summary}");
                    if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);
                    return (IsDone: true, Success: success, Summary: summary);
                }

                if (_consecutiveActionErrors >= MaxConsecutiveActionErrors)
                {
                    var failSummary = $"Aborting after {MaxConsecutiveActionErrors} consecutive failed actions (last: {resultText})";
                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                    return (IsDone: true, Success: false, Summary: failSummary);
                }

                recentSummaries.Add($"{toolName} → {(resultText.StartsWith("ok") ? "ok" : resultText)}");
                if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);
            }
            else
            {
                // CJ-P1-4: an unparseable reply used to loop the same prompt until
                // MaxTurns. Nudge the model once per miss; after the budget is spent,
                // end the session with a clear reason.
                _consecutiveUnparseableReplies++;
                if (_consecutiveUnparseableReplies >= MaxUnparseableReplies)
                {
                    var failSummary = $"Model returned no tool call and no parseable action in {MaxUnparseableReplies} consecutive replies (last content: {response.Content[..Math.Min(120, response.Content.Length)]})";
                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                    return (IsDone: true, Success: false, Summary: failSummary);
                }
                _messages.Add(ChatMessage.User("Your last reply contained no tool call and no parseable action line. Respond with exactly one tool call (or a done call when the task is complete)."));
            }
        }
        else
        {
            // CJ-P1-4: empty reply (no content, no tool calls) — same bounded nudge.
            _consecutiveUnparseableReplies++;
            if (_consecutiveUnparseableReplies >= MaxUnparseableReplies)
            {
                var failSummary = $"Model returned an empty reply in {MaxUnparseableReplies} consecutive turns";
                await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = failSummary, Success = false }, ct);
                return (IsDone: true, Success: false, Summary: failSummary);
            }
            _messages.Add(ChatMessage.User("Your last reply was empty. Respond with exactly one tool call."));
        }

        return (IsDone: false, Success: false, Summary: null);
    }

    /// <summary>
    /// CJ-P1-4: execution failures the model can recover from (stale ref, malformed
    /// args, unsupported key) become tool results. Safety vetoes and user declines are
    /// human/safety decisions — those still end the session immediately, fail-closed.
    /// </summary>
    private static bool IsTerminalExecutionError(string reason)
    {
        return reason.Contains("safety gate vetoed", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("veto", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("declined", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("kill", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("takeover", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replaces string interpolation with proper JSON encoding to handle
    /// backslashes, quotes, and other special characters in paths and text.
    /// FIX #4: JSON injection vulnerability in MapInstantCommand
    /// </summary>
    internal static (string ToolName, string ArgumentsJson, string? ElementRef) MapInstantCommand(InstantCommand cmd)
    {
        // CJ-P1-3: instant commands have no element list, so "#0" was always rejected by
        // RequireElement (index < 1) and every click/type/scroll instant command failed.
        // Target the focused/last element instead: "#focus" resolves to the last element
        // of the live UIA snapshot in InputPlanExecutor (or errors cleanly when the tree
        // is empty).
        return cmd.Kind switch
        {
            InstantCommandKind.ScrollUp => ("scroll", "{\"element\":\"#focus\",\"direction\":\"up\"}", "#focus"),
            InstantCommandKind.ScrollDown => ("scroll", "{\"element\":\"#focus\",\"direction\":\"down\"}", "#focus"),
            InstantCommandKind.NextTab => ("press", "{\"keys\":\"ctrl+tab\"}", null),
            InstantCommandKind.PreviousTab => ("press", "{\"keys\":\"ctrl+shift+tab\"}", null),
            InstantCommandKind.ZoomIn => ("press", new JsonObject { ["keys"] = "ctrl+=" }.ToJsonString(), null),
            InstantCommandKind.ZoomOut => ("press", new JsonObject { ["keys"] = "ctrl+-" }.ToJsonString(), null),
            InstantCommandKind.PressKey => ("press", new JsonObject { ["keys"] = FormatKey(cmd.Key, cmd.Modifiers) }.ToJsonString(), null),
            InstantCommandKind.Click => ("click", "{\"element\":\"#focus\"}", "#focus"),
            InstantCommandKind.DoubleClick => ("click", "{\"element\":\"#focus\",\"click\":\"double\"}", "#focus"),
            InstantCommandKind.RightClick => ("click", "{\"element\":\"#focus\",\"click\":\"right\"}", "#focus"),
            InstantCommandKind.TypeText => ("type", new JsonObject { ["element"] = "#focus", ["text"] = cmd.Text ?? "" }.ToJsonString(), "#focus"),
            InstantCommandKind.Open => ("open", new JsonObject { ["target"] = cmd.OpenArgument ?? "" }.ToJsonString(), null),
            InstantCommandKind.Again => ("scroll", new JsonObject { ["element"] = "#focus", ["direction"] = cmd.Direction == ScrollDirection.Up ? "up" : "down", ["amount"] = cmd.ScrollCount }.ToJsonString(), "#focus"),
            _ => ("press", "{\"keys\":\"unknown\"}", null)
        };
    }

    private static string FormatKey(KeyName key, ModifierMask modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierMask.Ctrl)) parts.Add("ctrl");
        if (modifiers.HasFlag(ModifierMask.Shift)) parts.Add("shift");
        if (modifiers.HasFlag(ModifierMask.Alt)) parts.Add("alt");
        if (modifiers.HasFlag(ModifierMask.Win)) parts.Add("win");
        parts.Add(key.ToString().ToLowerInvariant());
        return string.Join("+", parts);
    }

    /// <summary>
    /// CJ-P2-15: lenient parse of a model-supplied "success" argument. Real models
    /// send it as a bool, a "true"/"false" string (case-insensitive) or a 1/0 number;
    /// <c>GetValue&lt;bool&gt;()</c> threw InvalidOperationException on the string forms.
    /// Anything unrecognized parses as false (fail-closed: an ambiguous "success" must
    /// not look like a completed session).
    /// </summary>
    internal static bool ParseLenientBool(JsonNode? node)
    {
        if (node is null) return false;
        return node switch
        {
            JsonValue v when v.TryGetValue<bool>(out var b) => b,
            JsonValue v when v.TryGetValue<int>(out var i) => i != 0,
            JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
            JsonValue v when v.TryGetValue<string>(out var s) =>
                bool.TryParse(s, out var parsed) && parsed, // case-insensitive "true"/"false"
            _ => false,
        };
    }
}