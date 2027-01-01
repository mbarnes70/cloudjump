using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Uia;

namespace CloudJump.Safety;

/// <summary>Why a session stopped.</summary>
public enum StopReason
{
    /// <summary>Still running.</summary>
    None,

    /// <summary>The user hit the Esc-twice kill switch.</summary>
    KillSwitch,

    /// <summary>The user took over (input during a Drive batch).</summary>
    Takeover,

    /// <summary>The user explicitly cancelled / ended the session.</summary>
    UserCancel,

    /// <summary>The low-level hooks could not be installed (fail-closed).</summary>
    HookFailure,

    /// <summary>An unrecoverable error.</summary>
    Error,

    /// <summary>The app is shutting down.</summary>
    Shutdown,
}

/// <summary>Carries the <see cref="StopReason"/> to <see cref="SafetyService.Stopped"/> subscribers.</summary>
public sealed class SafetyStoppedEventArgs : EventArgs
{
    /// <summary>Why the session stopped.</summary>
    public StopReason Reason { get; }

    /// <summary>Construct the event args.</summary>
    public SafetyStoppedEventArgs(StopReason reason) => Reason = reason;
}

/// <summary>
/// The safety orchestrator (DESIGN.md §6.4). This is the client-side safety core:
/// it owns the confirmation gate, the "Esc twice" kill switch, takeover
/// detection, the mode policy, and the password/secure-field floor. It implements
/// <see cref="IActionGate"/> so <see cref="InputService"/> can veto synchronously,
/// and it exposes an async intent-level flow (<see cref="AssessAsync"/> /
/// <see cref="ConfirmIfNeededAsync"/>) that the planner calls <b>before</b> it
/// dispatches anything risky.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layering.</b> <see cref="Decide"/> is the synchronous backstop: it enforces
/// mode, the stopped state, and the password-field floor, and can only ever veto.
/// Risk confirmation is a separate, asynchronous concern handled at the intent
/// level via <see cref="ConfirmIfNeededAsync"/>, because a confirmation needs a
/// countdown the user can see — it cannot happen inside a synchronous veto.
/// </para>
/// <para>
/// <b>Fail-safe defaults.</b> A fresh instance is in <see cref="SessionMode.DryRun"/>
/// and every confirmation rule is on; <see cref="Restart"/> returns to DryRun, so
/// a crash or updater restart never resumes in a more permissive mode than it left.
/// </para>
/// </remarks>
public sealed class SafetyService : IActionGate, IDisposable
{
    private readonly SafetyConfig _config;
    private readonly ConfirmationGate _confirmations;
    private readonly IRawInputMonitor? _monitor;
    private readonly IRiskAdvisor? _advisor;
    private readonly IUIAutomationAdapter? _uia;
    private readonly Action? _releaseHeldInput;
    private readonly KillSwitchDetector _killDetector;
    private readonly TakeoverPolicy _takeoverPolicy;
    private readonly long? _syntheticTag;
    private readonly object _stateGate = new();

    private SessionMode _mode;
    private bool _stopped;
    private StopReason _stopReason;
    private bool _batchActive;
    private bool _monitoring;
    private string? _hookFailureDetail;

    /// <summary>The confirmation gate. The UI subscribes to its events to render countdown pills.</summary>
    public ConfirmationGate Confirmations => _confirmations;

    /// <summary>The effective safety config in use.</summary>
    public SafetyConfig Config => _config;

    /// <summary>The current session mode.</summary>
    public SessionMode Mode { get { lock (_stateGate) return _mode; } }

    /// <summary>True once the session has stopped and will veto everything until <see cref="Restart"/>.</summary>
    public bool IsStopped { get { lock (_stateGate) return _stopped; } }

    /// <summary>Why the session stopped, or <see cref="StopReason.None"/> while running.</summary>
    public StopReason CurrentStopReason { get { lock (_stateGate) return _stopReason; } }

    /// <summary>True when the low-level input hooks are actively observing.</summary>
    public bool HooksActive => _monitor?.IsActive ?? false;

    /// <summary>Detail about the last hook failure, if any.</summary>
    public string? HookFailureDetail => _hookFailureDetail;

    /// <summary>Raised when the session stops (kill switch, takeover, cancel, hook failure, shutdown).</summary>
    public event EventHandler<SafetyStoppedEventArgs>? Stopped;

    /// <summary>Raised when the session mode changes.</summary>
    public event EventHandler<SessionMode>? ModeChanged;

    /// <param name="config">Safety policy; defaults to a safe-on-everything config.</param>
    /// <param name="initialMode">Starting mode; defaults to DryRun (the safe default).</param>
    /// <param name="confirmationGate">Confirmation gate; one is created from <paramref name="config"/> if null.</param>
    /// <param name="rawInputMonitor">Low-level input monitor for kill switch / takeover; may be null (see <see cref="StartMonitoring"/>).</param>
    /// <param name="riskAdvisor">Optional additive risk advisor (e.g. a model decider); may be null.</param>
    /// <param name="uiaAdapter">Optional UIA adapter for the password-field floor; may be null.</param>
    /// <param name="releaseHeldInput">Invoked on stop to release held input (wire to <c>InputService.ForceReleaseAll</c>).</param>
    /// <param name="syntheticInputTag">The dwExtraInfo tag InputService stamps, so takeover can ignore the agent's own input.</param>
    /// <param name="clock">Monotonic ms clock for the kill switch; injectable for tests.</param>
    public SafetyService(
        SafetyConfig? config = null,
        SessionMode initialMode = SessionMode.DryRun,
        ConfirmationGate? confirmationGate = null,
        IRawInputMonitor? rawInputMonitor = null,
        IRiskAdvisor? riskAdvisor = null,
        IUIAutomationAdapter? uiaAdapter = null,
        Action? releaseHeldInput = null,
        uint? syntheticInputTag = null,
        Func<long>? clock = null)
    {
        _config = config ?? new SafetyConfig();
        _mode = initialMode;
        _confirmations = confirmationGate ?? new ConfirmationGate(_config);
        _monitor = rawInputMonitor;
        _advisor = riskAdvisor;
        _uia = uiaAdapter;
        _releaseHeldInput = releaseHeldInput;
        _killDetector = new KillSwitchDetector(_config.EscTwiceWindowMs, clock);
        _takeoverPolicy = new TakeoverPolicy(syntheticInputTag);
        _syntheticTag = syntheticInputTag.HasValue ? unchecked((long)syntheticInputTag.Value) : null;
        if (_monitor is not null) _monitor.InputObserved += OnRawInput;
        // CJ-P1-1 watchdog: if the production monitor loses its hooks and cannot
        // re-arm, fail closed — a session without its emergency brake must stop.
        if (_monitor is Win32RawInputMonitor win32Monitor)
            win32Monitor.HookLost += OnHookLost;
    }

    private void OnHookLost(string detail)
    {
        _hookFailureDetail = detail;
        Stop(StopReason.HookFailure);
    }

    // ---- IActionGate (synchronous backstop) ---------------------------------

    /// <summary>
    /// The synchronous veto consumed by <see cref="InputService"/>. Vetoes when the
    /// session is stopped, when the target is a password/secure field, or when the
    /// current mode forbids the request. Never allows an action it is unsure about.
    /// </summary>
    public GateDecision Decide(InputRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (IsStopped)
            return GateDecision.Veto($"session stopped ({CurrentStopReason})");

        // Password / secure-field floor (defense in depth — the UIA tree already omits these).
        IUIElement? element = request.Element;
        if (element is not null && _uia is not null && _uia.IsPasswordElement(element))
            return GateDecision.Veto("password/secure field: never acted on");

        SessionMode mode = Mode;
        return mode switch
        {
            SessionMode.DryRun => GateDecision.Veto("dry-run mode posts no input"),
            SessionMode.Guide => GateDecision.Veto("guide mode never acts"),
            SessionMode.Background => request.Mode == InputMode.Drive
                ? GateDecision.Veto("drive input not allowed while the session mode is background")
                : GateDecision.Allow(),
            SessionMode.Drive => !_config.DriveOptIn
                ? GateDecision.Veto("drive mode requires explicit opt-in")
                : _config.KillSwitchEnabled && !_monitoring
                    ? GateDecision.Veto("kill switch not armed: drive input refused")
                    : GateDecision.Allow(),
            _ => GateDecision.Veto("unknown session mode"),
        };
    }

    // ---- Mode ---------------------------------------------------------------

    /// <summary>
    /// Switch the session mode. Returns <c>false</c> (and changes nothing) when the
    /// session is stopped or when switching to Drive without the explicit opt-in.
    /// </summary>
    public bool SetMode(SessionMode mode)
    {
        if (IsStopped) return false;
        if (mode == SessionMode.Drive && !_config.DriveOptIn) return false;
        if (mode == SessionMode.Drive && _config.KillSwitchEnabled && !_monitoring) return false;
        lock (_stateGate) _mode = mode;
        ModeChanged?.Invoke(this, mode);
        return true;
    }

    // ---- Risk assessment + confirmation (intent level, async) ---------------

    /// <summary>
    /// Assess an intent against the heuristic floor, merged with the optional
    /// advisor so a model can only add caution. A throwing advisor is treated as
    /// abstention — the gate never weakens on error.
    /// </summary>
    public async Task<RiskAssessment> AssessAsync(ActionIntent intent, CancellationToken ct = default)
    {
        RiskAssessment assessment = RiskClassifier.Classify(intent, _config);
        if (_advisor is not null)
        {
            try
            {
                RiskAssessment? advice = await _advisor.AdviseAsync(intent, ct).ConfigureAwait(false);
                assessment = RiskClassifier.Merge(assessment, advice);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // genuine caller cancellation propagates
            }
            catch
            {
                // Advisor failure must not weaken the gate: keep the heuristic floor.
            }
        }
        return assessment;
    }

    /// <summary>
    /// Confirm an intent if it is risky. Returns <c>true</c> when it is safe to
    /// proceed (no confirmation needed, or the user allowed it), <c>false</c> when
    /// it must not run (denied / timed out to deny). Call this <b>before</b>
    /// dispatching the corresponding input.
    /// </summary>
    public async Task<bool> ConfirmIfNeededAsync(ActionIntent intent, string? prompt = null, CancellationToken ct = default)
    {
        RiskAssessment assessment = await AssessAsync(intent, ct).ConfigureAwait(false);
        if (!assessment.NeedsConfirmation) return true;

        var request = new ConfirmationRequest(
            ConfirmId: Guid.NewGuid().ToString("N"),
            Category: assessment.Category,
            Prompt: prompt ?? BuildPrompt(assessment.Category),
            CountdownMs: _config.ConfirmationCountdownMs);

        ConfirmationResult result = await _confirmations.RequestAsync(request, ct).ConfigureAwait(false);
        return result.ShouldProceed;
    }

    // ---- Batch tracking (for takeover) --------------------------------------

    /// <summary>Mark the start of a command batch (takeover applies during it in Drive).</summary>
    public void BeginBatch() { lock (_stateGate) _batchActive = true; }

    /// <summary>Mark the end of a command batch.</summary>
    public void EndBatch() { lock (_stateGate) _batchActive = false; }

    // ---- Monitoring lifecycle (fail-closed) ---------------------------------

    /// <summary>
    /// Install the low-level hooks and begin observing. Fail-closed: when the kill
    /// switch is enabled but no monitor is available or the hooks fail to install,
    /// the session stops (as if Esc were pressed) and this returns <c>false</c>.
    /// </summary>
    public bool StartMonitoring()
    {
        if (!_config.KillSwitchEnabled) return true; // kill switch explicitly disabled by config

        if (_monitor is null)
        {
            _hookFailureDetail = "Kill switch is enabled but no raw-input monitor is configured.";
            Stop(StopReason.HookFailure);
            return false;
        }
        if (_monitoring && _monitor.IsActive) return true;

        if (!_monitor.TryStart(out string? error))
        {
            _hookFailureDetail = error;
            Stop(StopReason.HookFailure);
            return false;
        }
        _hookFailureDetail = null;
        _monitoring = true;
        return true;
    }

    /// <summary>Stop observing and release the hooks.</summary>
    public void StopMonitoring()
    {
        _monitoring = false;
        try { _monitor?.Stop(); }
        catch { /* stopping must not throw */ }
    }

    // ---- Stop / restart -----------------------------------------------------

    /// <summary>
    /// Stop the session: release any held input, deny every pending confirmation,
    /// and veto all future decisions. Idempotent. Subsequent calls are no-ops.
    /// </summary>
    public void Stop(StopReason reason)
    {
        lock (_stateGate)
        {
            if (_stopped) return;
            _stopped = true;
            _stopReason = reason;
            _batchActive = false;
        }

        try { _releaseHeldInput?.Invoke(); }
        catch { /* release must not prevent the stop from completing */ }

        _confirmations.CancelAllPending();
        Stopped?.Invoke(this, new SafetyStoppedEventArgs(reason));
    }

    /// <summary>
    /// Begin a new session after a stop. Returns to <see cref="SessionMode.DryRun"/>
    /// by default so a crash or updater restart never resumes permissively; pass
    /// <paramref name="toMode"/> to resume in a specific (already opt-in'd) mode.
    /// </summary>
    public void Restart(SessionMode? toMode = null)
    {
        lock (_stateGate)
        {
            _stopped = false;
            _stopReason = StopReason.None;
            _batchActive = false;
            _mode = toMode ?? SessionMode.DryRun;
        }
        _killDetector.Reset();
        _hookFailureDetail = null;
        ModeChanged?.Invoke(this, Mode);
    }

    // ---- Raw input handling -------------------------------------------------

    private void OnRawInput(RawInputEvent e)
    {
        // Kill switch: two Escs in the window stop everything.
        // Tagged events are the agent's own synthetic input — skip them for the kill path
        // (same self-filter that takeover detection applies, 3 lines below).
        bool ours = _syntheticTag.HasValue && e.ExtraInfo.ToInt64() == _syntheticTag.Value;
        if (!ours && _killDetector.Observe(e))
        {
            Stop(StopReason.KillSwitch);
            return;
        }

        // Takeover: user input during a Drive batch stops the batch.
        if (_config.TakeoverEnabled && !IsStopped)
        {
            SessionMode mode = Mode;
            bool batch;
            lock (_stateGate) batch = _batchActive;
            if (_takeoverPolicy.IsTakeover(mode, batch, e))
                Stop(StopReason.Takeover);
        }
    }

    private static string BuildPrompt(RiskCategory category) => category switch
    {
        RiskCategory.Send => "Send this?",
        RiskCategory.Delete => "Delete this?",
        RiskCategory.Pay => "Complete this purchase?",
        RiskCategory.Credentials => "Enter credentials?",
        _ => "Confirm this action?",
    };

    /// <summary>Stop monitoring and release resources.</summary>
    public void Dispose()
    {
        StopMonitoring();
        if (_monitor is not null) _monitor.InputObserved -= OnRawInput;
        if (_monitor is Win32RawInputMonitor win32Monitor) win32Monitor.HookLost -= OnHookLost;
        GC.SuppressFinalize(this);
    }
}