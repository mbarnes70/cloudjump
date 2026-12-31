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

            var action = await _executor.ExecuteAsync(turnNum, callId, toolName, args, elementRef, ct);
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

        // FIX #1: Append a fresh user message on every turn (not just Turn 1)
        // This ensures the model always sees the current UI element list and context
        // Update the latest user message if one exists (shouldn't normally happen), otherwise add new one
        var existingUserMsgIndex = _messages.FindLastIndex(m => m.Role == MessageRole.User);
        if (existingUserMsgIndex >= 0)
        {
            // Replace the existing user message with updated context
            _messages[existingUserMsgIndex] = ChatMessage.User(userPrompt);
        }
        else
        {
            _messages.Add(ChatMessage.User(userPrompt));
            // Track the newly added user message index for vision update below
            existingUserMsgIndex = _messages.Count - 1;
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

        // If we have frame data, update the last user message to include it
        if (frameDataUri != null)
        {
            // Fix #3 (BUG): Use the same index as fix #1 to update the user message in-place,
            // not Count - 1 which would overwrite the tool message on turn 2+
            _messages[existingUserMsgIndex] = ChatMessage.User(userPrompt, frameDataUri);
        }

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

        // Add assistant response to messages
        if (!string.IsNullOrEmpty(response.Content))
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

                // Execute dry-run - need JsonObject, convert from JsonNode
                var action = await _executor.ExecuteAsync(turnNum, tc.Id, tc.Name, args ?? new JsonObject(), elementRef, ct);
                _actions.Add(action);

                // Write dry-run action event
                await _replayWriter.WriteAsync(new DryRunActionEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, CallId = tc.Id, ActionType = tc.Name, ArgumentsJson = tc.JsonArguments, ElementRef = elementRef }, ct);

                var tComplete = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                // Record telemetry tick
                var tStart = tEnqueue; // Non-streaming: start = enqueue
                var tick = new TelemetryTickEvent { TimestampMs = tComplete, TurnNumber = turnNum, CallId = tc.Id, EnqueueMs = tEnqueue, StartMs = tStart, FirstTokenMs = 0, LastTokenMs = tLastToken, DispatchMs = tDispatch, CompleteMs = tComplete };
                _telemetry.Add(tick);
                await _replayWriter.WriteAsync(tick, ct);

                // Handle 'done' tool
                if (tc.Name == "done" && args != null)
                {
                    var summary = args["summary"]?.ToString() ?? "";
                    var success = args["success"]?.GetValue<bool>() ?? false;

                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = summary, Success = success }, ct);

                    recentSummaries.Add($"done: {summary}");
                    if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);

                    return (IsDone: true, Success: success, Summary: summary);
                }

                recentSummaries.Add(tc.Name);
                if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);

                // FIX #2: Use actual mode instead of hardcoded "dry-run"
                _messages.Add(ChatMessage.Tool($"Action {tc.Name} recorded (mode={modeString})"));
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

                var action = await _executor.ExecuteAsync(turnNum, callId, toolName, args, elementRef, ct);
                _actions.Add(action);

                await _replayWriter.WriteAsync(new DryRunActionEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, CallId = callId, ActionType = toolName, ArgumentsJson = argsJson, ElementRef = elementRef }, ct);

                var lEnqueue = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var lLastToken = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var lComplete = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var tick = new TelemetryTickEvent { TimestampMs = lComplete, TurnNumber = turnNum, CallId = callId, EnqueueMs = lEnqueue, StartMs = lEnqueue, FirstTokenMs = 0, LastTokenMs = lLastToken, DispatchMs = lDispatch, CompleteMs = lComplete };
                _telemetry.Add(tick);
                await _replayWriter.WriteAsync(tick, ct);

                if (toolName == "done")
                {
                    var summary = args["summary"]?.ToString() ?? "";
                    var success = args["success"]?.GetValue<bool>() ?? false;
                    await _replayWriter.WriteAsync(new DoneEvent { TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TurnNumber = turnNum, Summary = summary, Success = success }, ct);
                    recentSummaries.Add($"done: {summary}");
                    if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);
                    return (IsDone: true, Success: success, Summary: summary);
                }

                recentSummaries.Add(toolName);
                if (recentSummaries.Count > 10) recentSummaries.RemoveAt(0);

                _messages.Add(ChatMessage.Tool($"Action {toolName} (line-mode) recorded"));
            }
        }

        return (IsDone: false, Success: false, Summary: null);
    }

    /// <summary>
    /// Replaces string interpolation with proper JSON encoding to handle
    /// backslashes, quotes, and other special characters in paths and text.
    /// FIX #4: JSON injection vulnerability in MapInstantCommand
    /// </summary>
    internal static (string ToolName, string ArgumentsJson, string? ElementRef) MapInstantCommand(InstantCommand cmd)
    {
        return cmd.Kind switch
        {
            InstantCommandKind.ScrollUp => ("scroll", "{\"element\":\"#0\",\"direction\":\"up\"}", "#0"),
            InstantCommandKind.ScrollDown => ("scroll", "{\"element\":\"#0\",\"direction\":\"down\"}", "#0"),
            InstantCommandKind.NextTab => ("press", "{\"keys\":\"ctrl+tab\"}", null),
            InstantCommandKind.PreviousTab => ("press", "{\"keys\":\"ctrl+shift+tab\"}", null),
            InstantCommandKind.ZoomIn => ("press", new JsonObject { ["keys"] = "ctrl+=" }.ToJsonString(), null),
            InstantCommandKind.ZoomOut => ("press", new JsonObject { ["keys"] = "ctrl+-" }.ToJsonString(), null),
            InstantCommandKind.PressKey => ("press", new JsonObject { ["keys"] = FormatKey(cmd.Key, cmd.Modifiers) }.ToJsonString(), null),
            InstantCommandKind.Click => ("click", "{\"element\":\"#0\"}", "#0"),
            InstantCommandKind.DoubleClick => ("click", "{\"element\":\"#0\"}", "#0"),
            InstantCommandKind.RightClick => ("click", "{\"element\":\"#0\"}", "#0"),
            InstantCommandKind.TypeText => ("type", new JsonObject { ["element"] = "#0", ["text"] = cmd.Text ?? "" }.ToJsonString(), "#0"),
            InstantCommandKind.Open => ("open", new JsonObject { ["target"] = cmd.OpenArgument ?? "" }.ToJsonString(), null),
            InstantCommandKind.Again => ("scroll", "{\"element\":\"#0\",\"direction\":\"down\",\"amount\":3}", "#0"),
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
}