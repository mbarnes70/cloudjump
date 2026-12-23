using System.Diagnostics;
using System.Text.Json.Nodes;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.Actions;

/// <summary>
/// A non-frozen composite executor that handles "scroll" and "open" locally
/// and delegates all other actions (click, type, press, wait, inspect, done)
/// to the frozen <see cref="InputPlanExecutor"/>.
/// This enables V1.1 scroll/open without unfreezing any project.
/// </summary>
public sealed class ActionDispatchExecutor : IDryRunExecutor
{
    private readonly IDryRunExecutor _inner;
    private readonly SafetyService _safety;
    private readonly Func<IntPtr>? _rootWindowProvider;
    private readonly IUIAutomationAdapter _adapter;
    private readonly Func<ProcessStartInfo, Process?>? _processLauncher;
    private readonly Func<string?>? _sessionIdProvider;

    private readonly List<DryRunAction> _actions = [];

    public ActionDispatchExecutor(
        IDryRunExecutor inner,
        SafetyService safety,
        IUIAutomationAdapter adapter,
        Func<IntPtr>? rootWindowProvider = null,
        Func<ProcessStartInfo, Process?>? processLauncher = null,
        Func<string?>? sessionIdProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _safety = safety ?? throw new ArgumentNullException(nameof(safety));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _rootWindowProvider = rootWindowProvider;
        _processLauncher = processLauncher ?? Process.Start;
        _sessionIdProvider = sessionIdProvider;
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

            await Task.Delay(10, ct); // Small delay between key presses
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

        // Small delay to let the target start
        await Task.Delay(200, ct);
    }
}