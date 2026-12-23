using CloudJump.Capture;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;

namespace CloudJump.App;

/// <summary>
/// Orchestrator-owned glue (Phase 2 wiring, HANDOFF-2026-12-18 NEXT WORK #2):
/// composes the real SafetyService facade, InputService and CaptureService for
/// the app lifetime.
///
///   - InputService's <see cref="IActionGate"/> is the SafetyService, so mode
///     rules, takeover, confirmations and kill-switch state gate every injected
///     action before it reaches the driver/sink.
///   - SafetyService's <c>releaseHeldInput</c> calls
///     <see cref="InputService.ForceRelease"/>, so the kill switch and takeover
///     can release keys held on our synthetic-input thread.
///   - CaptureService consults an <see cref="ExcludeListCapturePolicy"/> before
///     encoding. Hard refusals (WindowsTerminal, conhost/OpenConsole, Code,
///     third-party terminals) always apply; the user exclude list stays empty
///     until the settings UI (§6.10) lands.
///   - Kill-switch low-level hooks start with the composition
///     (<see cref="SafetyService.StartMonitoring"/>) and stop on
///     <see cref="Dispose"/>.
///
/// Deliberately NOT wired yet (documented deferrals):
///   - riskAdvisor: wiring a LocalModelDecider needs endpoint settings (§6.10);
///     SafetyService's built-in heuristic floor stays active regardless.
///   - uiaAdapter: RealUIAutomationAdapter is internal to CloudJump.Uia;
///     exposing it is a follow-up. InputService's own password refusal (P2-2)
///     stays in effect.
///   - The capture frame stream is not started: nothing consumes frames until
///     the real session pipeline (action executor task) exists. The policy is
///     consulted whenever CaptureService is invoked.
/// </summary>
public sealed class SafetyComposition : IDisposable
{
    /// <summary>The safety facade: gate, kill switch, takeover, confirmations.</summary>
    public SafetyService Safety { get; }

    /// <summary>Real input path (UIA patterns + SendInput sink), gated by Safety.</summary>
    public InputService Input { get; }

    /// <summary>Capture pipeline with exclusion-policy enforcement.</summary>
    public CaptureService Capture { get; }

    /// <summary>
    /// The gate the confirmation pill UI binds to (same object as
    /// <see cref="Safety.Confirmations"/>), so pills raised by the real safety
    /// flow render through the existing presenter.
    /// </summary>
    public ConfirmationGate PillGate => Safety.Confirmations;

    private SafetyComposition(SafetyService safety, InputService input, CaptureService capture)
    {
        Safety = safety;
        Input = input;
        Capture = capture;
    }

    public static SafetyComposition Create(SafetyConfig safetyConfig, SessionMode initialMode, ICapturePolicy? capturePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(safetyConfig);

        // Create InputService with coordinate input setting from AppSettings (default false)
        // Note: AppSettings is not passed here; CoordinateInputEnabled defaults to false in InputService.
        // Caller can set Input.CoordinateInputEnabled after creation if needed.
        InputService? input = null;

        // SafetyService first: releaseHeldInput resolves `input` lazily — the
        // closure reads the variable at call time, and the kill switch / takeover
        // can only fire after both exist. The Win32 raw-input monitor is REQUIRED
        // for the kill switch: StartMonitoring fails closed (HookFailure stop)
        // without it, so it must be composed here, not left null.
        var safety = new SafetyService(
            config: safetyConfig,
            initialMode: initialMode,
            releaseHeldInput: () => input?.ForceReleaseAll(),
            syntheticInputTag: InputService.DefaultTag,
            rawInputMonitor: new Win32RawInputMonitor());

        // Every planner-requested action passes through SafetyService.Decide.
        // tag defaults to InputService.DefaultTag, which is the syntheticInputTag
        // SafetyService uses to distinguish our injected input from the user's.
        input = new InputService(
            driver: new RealUIAPatternDriver(),
            sink: new RealInputSink(),
            gate: safety);

        // Policy: caller-supplied (live, e.g. MainWindow's MutableExcludeListCapturePolicy
        // fed by CaptureExclusionStore) or an empty user list — the hard-refusal
        // floor applies in both cases.
        var policy = capturePolicy ?? new ExcludeListCapturePolicy(Array.Empty<string>());
        var capture = new CaptureService(policy);

        return new SafetyComposition(safety, input, capture);
    }

    /// <summary>
    /// Creates a SafetyComposition with explicit AppSettings, wiring the
    /// CoordinateInputEnabled kill-switch to InputService.
    /// </summary>
    public static SafetyComposition Create(AppSettings settings, SafetyConfig safetyConfig, SessionMode initialMode, ICapturePolicy? capturePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(safetyConfig);

        InputService? input = null;

        var safety = new SafetyService(
            config: safetyConfig,
            initialMode: initialMode,
            releaseHeldInput: () => input?.ForceReleaseAll(),
            syntheticInputTag: InputService.DefaultTag,
            rawInputMonitor: new Win32RawInputMonitor());

        input = new InputService(
            driver: new RealUIAPatternDriver(),
            sink: new RealInputSink(),
            gate: safety);

        // Wire the coordinate input kill-switch from settings
        input.CoordinateInputEnabled = settings.General.CoordinateInputEnabled;

        var policy = capturePolicy ?? new ExcludeListCapturePolicy(Array.Empty<string>());
        var capture = new CaptureService(policy);

        return new SafetyComposition(safety, input, capture);
    }

    public void Dispose()
    {
        Safety.StopMonitoring();
        Input.ForceReleaseAll();
        Capture.Dispose();
        Safety.Dispose();
    }
}