using System.Diagnostics;
using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Actions;

/// <summary>
/// A non-frozen composite executor that handles "scroll", "open", and "drag" locally
/// and delegates all other actions (click, type, press, wait, inspect, done)
/// to the frozen <see cref="InputPlanExecutor"/>.
/// This enables V1.1 scroll/open/drag without unfreezing any project.
/// </summary>
public sealed class ActionDispatchExecutor : IDryRunExecutor
{
    private readonly IDryRunExecutor _inner;
    private readonly SafetyService _safety;
    private readonly Func<IntPtr>? _rootWindowProvider;
    private readonly IUIAutomationAdapter _adapter;
    private readonly Func<ProcessStartInfo, Process?>? _processLauncher;
    private readonly Func<string?>? _sessionIdProvider;
    private readonly InputService? _inputService;
    private readonly Func<IReadOnlyList<UiaNode>?>? _snapshotProvider;

    // CJ-P3-6: pacing between consecutive scroll key presses. The review asked
    // to replace the fixed Task.Delay with a bounded poll of the expected
    // state — but no pollable state exists here: key presses go through the
    // inner executor's gated input path, and the target application's scroll
    // offset is not exposed on IUIAutomationAdapter (no scroll-position or
    // viewport-state query). The pacing delay is therefore KEPT (typing/scroll
    // rate matters; without pacing the OS may coalesce or drop consecutive
    // synthetic key events) and capped via this named constant.
    // ActionDispatchExecutor has no options type yet, so this constant is the
    // single source of truth for this delay.
    private const int ScrollKeyPacingMs = 10;

    // CJ-P3-6: bounded settle delay after Process.Start for "open". No
    // observable state exists in this project that signals "the target is
    // ready": ShellExecute hands off to whatever handles the target (browser,
    // Explorer, mail client), and IUIAutomationAdapter has no window
    // enumeration or process-window query we could poll for the new app's
    // window. The settle delay is therefore KEPT and capped via this named
    // constant. Pacing matters: without a settle, an immediately following
    // action may target a window that has not come up yet.
    // ActionDispatchExecutor has no options type yet, so this constant is the
    // single source of truth for this delay.
    private const int OpenSettleDelayMs = 200;

    private readonly List<DryRunAction> _actions = [];

    public ActionDispatchExecutor(
        IDryRunExecutor inner,
        SafetyService safety,
        IUIAutomationAdapter adapter,
        Func<IntPtr>? rootWindowProvider = null,
        Func<ProcessStartInfo, Process?>? processLauncher = null,
        Func<string?>? sessionIdProvider = null,
        InputService? inputService = null,
        Func<IReadOnlyList<UiaNode>?>? snapshotProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _safety = safety ?? throw new ArgumentNullException(nameof(safety));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _rootWindowProvider = rootWindowProvider;
        _processLauncher = processLauncher ?? Process.Start;
        _sessionIdProvider = sessionIdProvider;
        _inputService = inputService;
        _snapshotProvider = snapshotProvider;
    }

    public async Task<DryRunAction> ExecuteAsync(
        int turnNumber,
        string callId,
        string toolName,
        JsonObject arguments,
        string? elementRef,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(toolName);

        var action = new DryRunAction
        {
            TurnNumber = turnNumber,
            ActionType = toolName,
            Parameters = arguments,
            ElementRef = elementRef,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CallId = callId,
        };

        try
        {
            switch (toolName)
            {
                case "scroll":
                    await ExecuteScrollAsync(turnNumber, arguments, elementRef, ct);
                    break;
                case "open":
                    await ExecuteOpenAsync(arguments, ct);
                    break;
                case "drag":
                    await ExecuteDragAsync(turnNumber, arguments, elementRef, ct);
                    break;
                default:
                    // Delegate to the frozen executor for all other actions
                    await _inner.ExecuteAsync(turnNumber, callId, toolName, arguments, elementRef, ct);
                    break;
            }
        }
        catch (PlanExecutionException)
        {
            _actions.Add(action);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Wrap validation/parse failures as recorded PlanExecutionException
            throw new PlanExecutionException($"{toolName} failed: {ex.Message}", ex);
        }

        _actions.Add(action);
        return action;
    }

    public IReadOnlyList<DryRunAction> GetRecordedActions() => _actions.AsReadOnly();

    public void Clear() => _actions.Clear();

    private async Task ExecuteScrollAsync(int turnNumber, JsonObject args, string? elementRef, CancellationToken ct)
    {
        // Parse arguments: direction (up/down), element (#N), amount (optional)
        string direction = args["direction"]?.ToString()?.ToLowerInvariant() ?? "down";
        int amount;

        // Parse amount with validation - non-integer values throw recorded PlanExecutionException
        if (args["amount"] is not null)
        {
            try
            {
                amount = args["amount"]!.GetValue<int>();
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
            {
                throw new PlanExecutionException($"scroll amount must be an integer (got '{args["amount"]}')", ex);
            }
        }
        else
        {
            amount = 3; // default 3 key presses
        }

        if (direction is not ("up" or "down"))
            throw new PlanExecutionException($"scroll direction must be 'up' or 'down' (got '{direction}')");

        // Cap amount to 1-20, matching InputPlanExecutor + InputService Validate
        if (amount < 1 || amount > 20)
            throw new PlanExecutionException($"scroll amount must be between 1 and 20 (got {amount})");

        // Check safety gate with ActionIntent for scroll
        var intent = new ActionIntent("scroll", Target: elementRef ?? "viewport", Detail: $"direction={direction}, amount={amount}");
        var assessment = await _safety.AssessAsync(intent, ct);

        // Apply mode rules (mirror SafetyService.Decide logic for DryRun/Guide/Background/Drive)
        var mode = _safety.Mode;
        if (mode == SessionMode.DryRun)
        {
            // Dry-run: record only, don't execute
            return;
        }

        // FIX 1: Guide mode - reject BEFORE any confirmation prompt
        // Guide mode never acts (frozen safety invariant). The confirmation branch was dead code
        // because SafetyService.Decide vetoes ALL Guide input ("guide mode never acts").
        if (mode == SessionMode.Guide)
        {
            throw new PlanExecutionException("scroll not available in guide mode — guide mode never acts (use Background or Drive)");
        }

        // Synchronous safety gate veto for stopped session (critical for all modes)
        if (_safety.IsStopped)
            throw new PlanExecutionException($"safety gate vetoed scroll: session stopped ({_safety.CurrentStopReason})");

        // For Background/Drive modes, also run the full sync gate check (password field, mode compatibility)
        if (mode == SessionMode.Background || mode == SessionMode.Drive)
        {
            uint vk = direction == "down" ? 0x22u : 0x21u; // VK_PAGE_DOWN : VK_PAGE_UP
            IntPtr targetWindow = _rootWindowProvider?.Invoke() ?? IntPtr.Zero;
            var gateRequest = new InputRequest
            {
                Kind = InputActionKind.PressKey,
                Mode = InputMode.Background,
                Element = null, // Will be resolved by inner executor
                VirtualKey = vk,
                TargetWindow = targetWindow,
            };
            var gateDecision = _safety.Decide(gateRequest);
            if (!gateDecision.Allowed)
                throw new PlanExecutionException($"safety gate vetoed scroll: {gateDecision.Reason ?? "no reason given"}");
        }

        // In Drive mode with coordinate input enabled, try coordinate path first
        // If it fails for any reason, fall back to keyboard (never fail a scroll the keyboard path could do)
        if (mode == SessionMode.Drive && _inputService?.CoordinateInputEnabled == true)
        {
            bool coordinateSucceeded = await TryCoordinateScrollAsync(direction, amount, elementRef, ct);
            if (coordinateSucceeded)
                return;
            // Fall through to keyboard fallback
        }

        // Execute the scroll via keyboard keys (PageDown/PageUp) through inner executor's press path
        await PerformScrollAsync(turnNumber, direction, amount, elementRef, ct);
    }

    private async Task ExecuteOpenAsync(JsonObject args, CancellationToken ct)
    {
        // Parse arguments: target (app|folder|url|mailto)
        string target = args["target"]?.ToString()?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(target))
            throw new PlanExecutionException("open target is required but missing or empty");

        var config = _safety.Config;

        // Tier 2 (D): input sanitization — reject control characters, embedded
        // quotes, backticks and shell metacharacters before any other
        // processing. ShellExecute parses the FileName string, so a malformed
        // target is rejected outright (never confirmed, never launched).
        if (config.RejectMalformedOpenTargets)
        {
            IReadOnlyList<char> offenders = RiskClassifier.GetMalformedOpenTargetChars(target);
            if (offenders.Count > 0)
            {
                string list = string.Join(", ", offenders.Select(c => c < ' ' ? $"U+{(int)c:X2}" : c.ToString()));
                EmitOpenAudit(target, RiskCategory.None, needsConfirmation: false, _safety.Mode, allowed: false);
                throw new PlanExecutionException($"open target rejected (disallowed characters: {list})");
            }
        }

        // Check safety gate with ActionIntent for open. Since V1.1 Tier 2,
        // RiskClassifier.Classify also runs dangerous-target detection
        // (mailto:/UNC/exe-extensions/non-allowlisted scheme → OpenDangerous),
        // so the assessment below already carries the forced-confirmation flag.
        var intent = new ActionIntent("open", Target: target, Detail: "launch application/folder/url");
        var assessment = await _safety.AssessAsync(intent, ct);

        var mode = _safety.Mode;
        if (mode == SessionMode.DryRun)
        {
            // Dry-run: record only, don't execute.
            EmitOpenAudit(target, assessment.Category, assessment.NeedsConfirmation, mode, allowed: true);
            return;
        }

        // Guide mode is read-only (frozen invariant; D-16 Option A rejection copy):
        // it never acts. Open was the ONLY place in the system that executed in
        // Guide mode (Process.Start), violating the invariant.
        if (mode == SessionMode.Guide)
        {
            EmitOpenAudit(target, assessment.Category, assessment.NeedsConfirmation, mode, allowed: false);
            throw new PlanExecutionException("Guide mode is read-only — switch to Drive to let me act");
        }

        // Synchronous safety gate veto for stopped session (critical for all modes)
        if (_safety.IsStopped)
        {
            EmitOpenAudit(target, assessment.Category, assessment.NeedsConfirmation, mode, allowed: false);
            throw new PlanExecutionException($"safety gate vetoed open: session stopped ({_safety.CurrentStopReason})");
        }

        // For Background/Drive modes, also run the full sync gate check
        if (mode == SessionMode.Background || mode == SessionMode.Drive)
        {
            IntPtr targetWindow = _rootWindowProvider?.Invoke() ?? IntPtr.Zero;
            var gateRequest = new InputRequest
            {
                Kind = InputActionKind.Invoke, // Open is a launch action, closest to Invoke
                Mode = InputMode.Background,
                Element = null,
                TargetWindow = targetWindow,
            };
            var gateDecision = _safety.Decide(gateRequest);
            if (!gateDecision.Allowed)
            {
                EmitOpenAudit(target, assessment.Category, assessment.NeedsConfirmation, mode, allowed: false);
                throw new PlanExecutionException($"safety gate vetoed open: {gateDecision.Reason ?? "no reason given"}");
            }
        }

        // Tier 2 (B): dangerous targets force confirmation in ALL modes
        // (Background/Drive — Guide rejected above, DryRun recorded above).
        if (assessment.NeedsConfirmation)
        {
            string? prompt = assessment.Category == RiskCategory.OpenDangerous
                ? $"Open dangerous target: {TruncateTarget(target)} ({string.Join("; ", RiskClassifier.GetDangerousOpenTargetReasons(target, config))})"
                : null; // let ConfirmIfNeededAsync build the category's default prompt
            bool confirmed = await _safety.ConfirmIfNeededAsync(intent, prompt, ct);
            if (!confirmed)
            {
                EmitOpenAudit(target, assessment.Category, needsConfirmation: true, mode, allowed: false);
                throw new PlanExecutionException($"user declined to open dangerous target: {TruncateTarget(target)}");
            }
        }

        // Tier 2 (E): audit record emitted before launch
        EmitOpenAudit(target, assessment.Category, assessment.NeedsConfirmation, mode, allowed: true);

        // Execute the open
        await PerformOpenAsync(target, ct);
    }

    /// <summary>
    /// Emit a structured <see cref="OpenAuditRecord"/> through the configured
    /// <see cref="SafetyConfig.OpenAuditSink"/>. A null sink is a no-op (open
    /// still works without the audit trail); a throwing sink never breaks the
    /// open flow — audit logging must not be a denial-of-service vector.
    /// </summary>
    private void EmitOpenAudit(string target, RiskCategory category, bool needsConfirmation, SessionMode mode, bool allowed)
    {
        Action<OpenAuditRecord>? sink = _safety.Config.OpenAuditSink;
        if (sink is null) return;

        var record = new OpenAuditRecord(
            Target: target,
            Category: category,
            NeedsConfirmation: needsConfirmation,
            Mode: mode,
            Allowed: allowed,
            Timestamp: DateTimeOffset.UtcNow,
            SessionId: _sessionIdProvider?.Invoke());

        try
        {
            sink(record);
        }
        catch
        {
            // Swallow: a broken audit sink must not disable the open action.
        }
    }

    /// <summary>Keep confirmation prompts and exception text short.</summary>
    private static string TruncateTarget(string target)
        => target.Length <= 120 ? target : target[..117] + "...";

    private async Task PerformScrollAsync(int turnNumber, string direction, int amount, string? elementRef, CancellationToken ct)
    {
        // Translate scroll to keyboard PageDown/PageUp key presses via the inner executor's "press" action
        // This uses the existing gated keyboard input path (InputService -> SafetyService.Decide -> InputService.BackgroundRawKeyAsync)
        string key = direction == "down" ? "pagedown" : "pageup";

        for (int i = 0; i < amount; i++)
        {
            ct.ThrowIfCancellationRequested();

            // Delegate each key press to the frozen inner executor (which routes through InputService)
            // FIX 4: Pass the real turnNumber through (was 0), keep the -scroll-{i} callId suffix
            var pressArgs = new JsonObject { ["keys"] = JsonValue.Create(key) };
            await _inner.ExecuteAsync(turnNumber, $"{elementRef ?? "viewport"}-scroll-{i}", "press", pressArgs, elementRef, ct);

            await Task.Delay(ScrollKeyPacingMs, ct); // Pacing between key presses — capped named constant (CJ-P3-6, see field comment)
        }
    }

    private async Task PerformOpenAsync(string target, CancellationToken ct)
    {
        // Use Process.Start with UseShellExecute for URLs, folders, apps, mailto:
        var psi = new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true, // Required for URLs, folders, mailto:, app names
            Verb = "open"
        };

        try
        {
            // FIX 2: Use injectable launcher seam (defaults to Process.Start)
            _processLauncher!(psi);
        }
        catch (Exception ex)
        {
            throw new PlanExecutionException($"failed to open '{target}': {ex.Message}", ex);
        }

        // Bounded settle delay to let the target start — capped named constant
        // (CJ-P3-6, see field comment); no pollable "target ready" state exists.
        await Task.Delay(OpenSettleDelayMs, ct);
    }

    // ===== Coordinate input (proposal: docs/PROPOSAL-coordinate-input.md) =====

    /// <summary>
    /// A resolved element and its bounding-rectangle center in screen pixels.
    /// </summary>
    /// <param name="Element">The live UIA element.</param>
    /// <param name="Center">Center of the element's bounding rectangle (screen pixels).</param>
    private record ResolvedElement(IUIElement Element, System.Drawing.Point Center);

    /// <summary>
    /// Attempt coordinate-based scroll in Drive mode. Returns true if the coordinate
    /// path succeeded, false if the keyboard fallback should run. Never throws for
    /// resolution/input failures — a scroll the keyboard could do must not fail.
    /// </summary>
    private async Task<bool> TryCoordinateScrollAsync(string direction, int amount, string? elementRef, CancellationToken ct)
    {
        if (_inputService is null)
            return false; // No InputService - keyboard fallback

        ResolvedElement? target = TryResolveElement(elementRef);
        if (target is null)
            return false; // no snapshot / stale ref / viewport → keyboard fallback

        // Move to the element center, then wheel-scroll there.
        // Wheel delta: 120 per notch (positive = forward/up, negative = backward/down).
        int wheelDelta = direction == "down" ? -(120 * amount) : (120 * amount);
        var records = new List<CoordinateInputRecord>
        {
            new(IsMove: true, X: target.Center.X, Y: target.Center.Y),
            new(IsDown: false, X: target.Center.X, Y: target.Center.Y, WheelDelta: wheelDelta),
        };

        InputResult result = await _inputService.ExecuteCoordinateInputAsync(records, ct);
        return result.Succeeded;
    }

    /// <summary>
    /// Execute truncation-safe drag action (proposal §3):
    /// DOWN at start → interpolated MOVE waypoints → UP at target.
    /// On ANY failure, deliver a compensating button-up via the gated path so no
    /// button is ever left physically held.
    /// </summary>
    private async Task ExecuteDragAsync(int turnNumber, JsonObject args, string? elementRef, CancellationToken ct)
    {
        if (_inputService is null)
            throw new PlanExecutionException("drag requires coordinate input (InputService not configured)");

        // Parse drag arguments: planner schema sends "from"/"to"; "start"/"end" accepted as legacy fallback.
        string? startRef = (args["from"]?.ToString()?.Trim()) ?? (args["start"]?.ToString()?.Trim());
        string? endRef = (args["to"]?.ToString()?.Trim()) ?? (args["end"]?.ToString()?.Trim());

        if (string.IsNullOrWhiteSpace(startRef))
            throw new PlanExecutionException("drag 'from' (or legacy 'start') element reference is required");
        if (string.IsNullOrWhiteSpace(endRef))
            throw new PlanExecutionException("drag 'to' (or legacy 'end') element reference is required");

        int steps = 10; // default interpolation steps
        if (args["steps"] is not null)
        {
            try
            {
                steps = args["steps"]!.GetValue<int>();
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
            {
                throw new PlanExecutionException($"drag steps must be an integer (got '{args["steps"]}')", ex);
            }
        }

        if (steps < 2)
            throw new PlanExecutionException($"drag steps must be at least 2 (got {steps})");
        if (steps > 50)
            throw new PlanExecutionException($"drag steps must not exceed 50 (got {steps})");

        // Check safety gate
        var intent = new ActionIntent("drag", Target: startRef, Detail: $"start={startRef}, end={endRef}, steps={steps}");
        var assessment = await _safety.AssessAsync(intent, ct);

        var mode = _safety.Mode;
        if (mode == SessionMode.DryRun)
        {
            // Dry-run: record only
            return;
        }

        if (mode == SessionMode.Guide)
        {
            throw new PlanExecutionException("drag not available in guide mode — guide mode never acts (use Background or Drive)");
        }

        if (_safety.IsStopped)
            throw new PlanExecutionException($"safety gate vetoed drag: session stopped ({_safety.CurrentStopReason})");

        // Drag ONLY works in Drive mode (the coordinate gate hardcodes Mode=Drive);
        // Background mode has no coordinate input path (keyboard only).
        if (mode != SessionMode.Drive)
        {
            throw new PlanExecutionException("drag requires Drive mode (coordinate input not available in Background)");
        }

        // Resolve start and end elements (fail-closed: drag NEEDS both coordinates)
        ResolvedElement? startElement = TryResolveElement(startRef);
        ResolvedElement? endElement = TryResolveElement(endRef);
        if (startElement is null)
            throw new PlanExecutionException($"drag failed: could not resolve start element '{startRef}'");
        if (endElement is null)
            throw new PlanExecutionException($"drag failed: could not resolve end element '{endRef}'");

        // Build drag coordinate records: DOWN → MOVE waypoints → UP
        var records = new List<CoordinateInputRecord>
        {
            // 1. DOWN at start position
            new(IsDown: true, X: startElement.Center.X, Y: startElement.Center.Y),
        };

        // 2. Interpolated MOVE waypoints (t=1/steps .. 1 inclusive, ending exactly at target)
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            int x = (int)Math.Round(startElement.Center.X + (endElement.Center.X - startElement.Center.X) * t);
            int y = (int)Math.Round(startElement.Center.Y + (endElement.Center.Y - startElement.Center.Y) * t);
            records.Add(new(IsMove: true, X: x, Y: y));
        }

        // 3. UP at end position (truncation-safe: the final record is always the button-up,
        //    so a truncated/rejected tail can never leave the button held without a
        //    compensating release — which we also deliver explicitly on any failure below)
        records.Add(new(IsDown: false, X: endElement.Center.X, Y: endElement.Center.Y));

        // Call the gated coordinate entry
        // Wrap in try/catch to ensure button-up is delivered even on exception/cancellation.
        // A cancelled token must not prevent the compensating release.
        InputResult result;
        try
        {
            result = await _inputService.ExecuteCoordinateInputAsync(records, ct);
        }
        catch (Exception)
        {
            // HARD REQUIREMENT: on ANY exception (incl. OCE), deliver compensating button-up
            // at the last attempted position to ensure no button is left physically held.
            CoordinateInputRecord last = records[^1];
            await DeliverCompensatingButtonUpAsync(last.X, last.Y, CancellationToken.None);
            throw;
        }

        if (!result.Succeeded)
        {
            // HARD REQUIREMENT: on ANY failure, deliver a compensating button-up
            // at the last attempted position to ensure no button is left physically held.
            CoordinateInputRecord last = records[^1];
            await DeliverCompensatingButtonUpAsync(last.X, last.Y, ct);

            string reason = result.FailReason != InputFailReason.None
                ? result.FailReason.ToString()
                : (result.Detail ?? "unknown reason");
            throw new PlanExecutionException($"drag failed: {reason}");
        }
    }

    /// <summary>
    /// Deliver a compensating button-up at the given coordinates via the gated path.
    /// Called when drag fails at any point to ensure no button is left held.
    /// Best-effort: never throws; the caller handles the original failure.
    /// </summary>
    private async Task DeliverCompensatingButtonUpAsync(int x, int y, CancellationToken ct)
    {
        var records = new List<CoordinateInputRecord>
        {
            new(IsDown: false, X: x, Y: y),
        };

        // Best effort — never throw; compensation must not interfere with the
        // caller's handling of the original failure (including cancellation).
        // Even on OCE, we attempt compensation with CancellationToken.None since
        // a cancelled token would veto the release itself (InputService ledger guarantees cleanup
        // via ForceReleaseAll, but we attempt the button-up defensively here).
        try
        {
            await _inputService!.ExecuteCoordinateInputAsync(records, CancellationToken.None);
        }
        catch
        {
            // Swallow: compensation is best-effort, must not transform the original failure.
        }
    }

    /// <summary>
    /// Resolve an element reference ("#N" from the element list) to a live element
    /// plus its bounding-rectangle center, mirroring InputPlanExecutor.RequireElement's
    /// snapshot-based resolution but returning null (fail-closed) instead of throwing.
    /// "viewport" and malformed refs resolve to null.
    /// </summary>
    private ResolvedElement? TryResolveElement(string? elementRef)
    {
        if (string.IsNullOrWhiteSpace(elementRef) || elementRef == "viewport")
            return null;
        if (elementRef[0] != '#' || !int.TryParse(elementRef[1..], out int index) || index < 1)
            return null;

        try
        {
            IReadOnlyList<UiaNode>? nodes = _snapshotProvider?.Invoke();
            if (nodes is null || index > nodes.Count)
                return null;

            UiaNode node = nodes[index - 1];
            int[] runtimeId = [(int)(node.RuntimeId >> 32), (int)(node.RuntimeId & 0xFFFFFFFF)];
            IUIElement? element = _adapter.GetElementByRuntimeId(runtimeId);
            if (element is null || _adapter.GetRuntimeIdAsLong(element) != node.RuntimeId)
                return null;

            System.Drawing.Rectangle rect = _adapter.GetBoundingRectangle(element);
            var center = new System.Drawing.Point(
                (int)Math.Round((rect.Left + rect.Right) / 2.0),
                (int)Math.Round((rect.Top + rect.Bottom) / 2.0));
            return new ResolvedElement(element, center);
        }
        catch
        {
            return null; // fail-closed: caller falls back (scroll) or reports (drag)
        }
    }
}
