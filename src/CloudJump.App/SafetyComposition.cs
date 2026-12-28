using CloudJump.Brain.Decider;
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
///   - riskAdvisor: wired to DeciderRiskAdvisor when a decider endpoint is
///     configured in <see cref="AppSettings.Connections.LlmEndpoint"/>; when
///     null or empty, SafetyService runs Tier-1 heuristics only (advisor remains
///     null, no network calls). Fail-closed: advisor errors are abstentions.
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
    /// The risk advisor wired into <see cref="Safety"/>, or null when no decider
    /// endpoint is configured (Tier-1 heuristics only). Exposed as an injection
    /// seam for testing.
    /// </summary>
    public IRiskAdvisor? RiskAdvisor { get; }

    /// <summary>
    /// The gate the confirmation pill UI binds to (same object as
    /// <see cref="Safety.Confirmations"/>), so pills raised by the real safety
    /// flow render through the existing presenter.
    /// </summary>
    public ConfirmationGate PillGate => Safety.Confirmations;

    private SafetyComposition(SafetyService safety, InputService input, CaptureService capture, IRiskAdvisor? riskAdvisor)
    {
        Safety = safety;
        Input = input;
        Capture = capture;
        RiskAdvisor = riskAdvisor;
    }

    /// <summary>
    /// Creates a SafetyComposition without settings-aware features.
    /// Forwards to the settings-accepting overload with null settings.
    /// </summary>
    public static SafetyComposition Create(SafetyConfig safetyConfig, SessionMode initialMode, ICapturePolicy? capturePolicy = null)
        => Create(settings: null, safetyConfig, initialMode, capturePolicy);

    /// <summary>
    /// Creates a SafetyComposition with explicit AppSettings, wiring the
    /// CoordinateInputEnabled kill-switch to InputService and, when configured,
    /// a DeciderRiskAdvisor into SafetyService.
    /// </summary>
    /// <param name="settings">AppSettings; if null, defaults apply (no advisor, coordinate input off).</param>
    public static SafetyComposition Create(
        AppSettings? settings,
        SafetyConfig safetyConfig,
        SessionMode initialMode,
        ICapturePolicy? capturePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(safetyConfig);

        // Build risk advisor: null when no endpoint configured ensures Tier-1 behavior unchanged.
        IRiskAdvisor? riskAdvisor = BuildRiskAdvisor(settings?.Connections);

        // InputService: lazily captured for releaseHeldInput closure.
        InputService? input = null;

        var safety = new SafetyService(
            config: safetyConfig,
            initialMode: initialMode,
            releaseHeldInput: () => input?.ForceReleaseAll(),
            syntheticInputTag: InputService.DefaultTag,
            rawInputMonitor: new Win32RawInputMonitor(),
            riskAdvisor: riskAdvisor);

        input = new InputService(
            driver: new RealUIAPatternDriver(),
            sink: new RealInputSink(),
            gate: safety);

        // Wire CoordinateInputEnabled from settings (if any).
        if (settings is not null)
            input.CoordinateInputEnabled = settings.General.CoordinateInputEnabled;

        // Capture policy: caller-supplied or empty floor (hard refusals still apply).
        var policy = capturePolicy ?? new ExcludeListCapturePolicy(Array.Empty<string>());
        var capture = new CaptureService(policy);

        return new SafetyComposition(safety, input, capture, riskAdvisor);
    }

    /// <summary>
    /// Builds a DeciderRiskAdvisor when a decider endpoint is configured.
    /// Returns null (Tier-1 only, no network calls) when the endpoint is not set.
    /// </summary>
    private static IRiskAdvisor? BuildRiskAdvisor(ConnectionSettings? connections)
    {
        if (connections is null) return null;
        if (string.IsNullOrWhiteSpace(connections.LlmEndpoint)) return null;

        // Construct DeciderConfig from connection settings, mirroring MainWindow's planner build.
        var deciderConfig = new DeciderConfig
        {
            Provider = $"openai-compatible:{connections.LlmEndpoint}",
            ModelOverride = connections.LlmModel,
            Endpoint = connections.LlmEndpoint,
            ApiKeyEnvironmentVariable = connections.ApiKeyEnvVar,
            DefaultTimeoutSeconds = connections.TimeoutSeconds > 0 ? connections.TimeoutSeconds : 30,
            HopTimeoutMilliseconds = 5000  // aligned with DeciderChain default
        };

        try
        {
            var localDecider = LocalModelDecider.CreateFromConfig(deciderConfig);
            var chain = new DeciderChain(
                local: localDecider,
                planner: null,
                heuristics: new HeuristicDecider());

            return new DeciderRiskAdvisor(chain);
        }
        catch
        {
            // Fail-closed: any construction error (malformed config) disables the advisor,
            // leaving Tier-1 heuristics as the safety floor. This preserves existing behavior.
            return null;
        }
    }

    public void Dispose()
    {
        Safety.StopMonitoring();
        Input.ForceReleaseAll();
        Capture.Dispose();
        Safety.Dispose();
    }
}