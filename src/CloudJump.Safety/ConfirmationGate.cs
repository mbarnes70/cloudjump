using System;

namespace CloudJump.Safety;

/// <summary>The effective outcome of a confirmation request.</summary>
public enum ConfirmationOutcome
{
    /// <summary>The user (or the auto-proceed countdown) allowed the action.</summary>
    Allowed,

    /// <summary>The user denied / cancelled the action.</summary>
    Denied,
}

/// <summary>
/// A confirmation request handed to the UI. The UI renders it as a countdown
/// pill ("Send in 30 s — Cancel / Now", DESIGN.md §4.2) and resolves it by
/// calling <see cref="ConfirmationGate.Resolve"/>.
/// </summary>
/// <param name="ConfirmId">Unique id used to resolve this request.</param>
/// <param name="Category">The risk class being confirmed.</param>
/// <param name="Prompt">Human-readable prompt shown on the pill.</param>
/// <param name="CountdownMs">How long the pill counts down before it auto-resolves.</param>
public sealed record ConfirmationRequest(string ConfirmId, RiskCategory Category, string Prompt, int CountdownMs);

/// <summary>
/// The resolved result of a confirmation. <see cref="ShouldProceed"/> is the
/// single value callers should branch on.
/// </summary>
public sealed record ConfirmationResult
{
    /// <summary>The effective decision.</summary>
    public required ConfirmationOutcome Outcome { get; init; }

    /// <summary>True when the decision came from the countdown expiring rather than a click.</summary>
    public required bool TimedOut { get; init; }

    /// <summary>The request that was resolved.</summary>
    public required ConfirmationRequest Request { get; init; }

    /// <summary>Convenience: proceed iff allowed.</summary>
    public bool ShouldProceed => Outcome == ConfirmationOutcome.Allowed;
}

/// <summary>
/// The confirmation gate (DESIGN.md §6.4): risky actions must be confirmed by the
/// user before they run. Each request opens a countdown; the UI resolves it with
/// Allow (Now) or Deny (Cancel). If the countdown expires, the configured posture
/// applies — <see cref="SafetyConfig.CountdownAutoProceeds"/> lets it proceed
/// ("Send in 30 s") or deny it.
/// </summary>
/// <remarks>
/// The wait is driven by an injectable delay so tests never sleep in real time.
/// All public state is guarded by a lock; resolution is idempotent (the first
/// resolver wins, later calls are no-ops).
/// </remarks>
public sealed class ConfirmationGate : IDisposable
{
    private readonly SafetyConfig _config;
    private readonly Func<int, CancellationToken, Task> _delay;
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Raised when a confirmation is opened (the UI should show the pill).</summary>
    public event Action<ConfirmationRequest>? Requested;

    /// <summary>Raised when a confirmation resolves, however it resolved.</summary>
    public event Action<ConfirmationResult>? Resolved;

    /// <summary>
    /// CJ-P3-12 diagnostic: raised when a <see cref="Requested"/> subscriber throws.
    /// The exception is contained (the request still resolves via the countdown);
    /// this is the only place the fault is reported.
    /// </summary>
    public event Action<Exception>? SubscriberFaulted;

    /// <param name="config">Safety config (reads <see cref="SafetyConfig.CountdownAutoProceeds"/>).</param>
    /// <param name="delay">
    /// Awaitable delay of <c>ms</c> milliseconds that observes <paramref name="ct"/>.
    /// Inject a fast/controllable one in tests; defaults to <see cref="Task.Delay(int, CancellationToken)"/>.
    /// </param>
    public ConfirmationGate(SafetyConfig config, Func<int, CancellationToken, Task>? delay = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _delay = delay ?? ((ms, ct) => Task.Delay(ms, ct));
    }

    /// <summary>How many confirmations are currently awaiting a decision.</summary>
    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>
    /// Open a confirmation and await its resolution. Returns the effective result.
    /// The returned task completes when the user resolves, the countdown expires,
    /// or <paramref name="ct"/> is cancelled (treated as a denial).
    /// </summary>
    public Task<ConfirmationResult> RequestAsync(ConfirmationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.ConfirmId))
            throw new ArgumentException("ConfirmId must be non-empty.", nameof(request));

        var pending = new Pending(request);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pending.Cts = cts;

        lock (_gate)
        {
            if (_pending.ContainsKey(request.ConfirmId))
                throw new ArgumentException($"A confirmation with id '{request.ConfirmId}' is already pending.", nameof(request));
            _pending[request.ConfirmId] = pending;
        }

        // Capture the linked token BEFORE notifying subscribers: a fast resolver can
        // complete synchronously inside the Requested handler, which disposes the CTS —
        // touching cts.Token afterwards would throw ObjectDisposedException (CR-V2 review).
        CancellationToken countdownToken = cts.Token;

        // Notify subscribers first so the pill is always visible before any
        // resolution can occur — a fast countdown or an already-cancelled caller
        // must not fire Resolved before Requested (stale-pill race).
        try
        {
            Requested?.Invoke(request);
        }
        catch (Exception ex)
        {
            // CJ-P3-12: a throwing subscriber must not leak the pending entry + CTS
            // or hang the caller. Contain it and still run the countdown so the
            // request resolves (Denied on timeout) instead of never completing.
            try { SubscriberFaulted?.Invoke(ex); }
            catch { /* diagnostic must never escalate the fault */ }
        }

        // Fire the countdown in the background; it completes the TCS on expiry or cancel.
        // The captured token stays usable after CTS disposal (Complete cancels first, so
        // an already-resolved request short-circuits the delay into the idempotent path).
        _ = RunCountdownAsync(request, countdownToken);
        return pending.Tcs.Task;
    }

    /// <summary>
    /// Resolve a pending confirmation as the user's explicit decision. Returns
    /// <c>true</c> if this call resolved it, <c>false</c> if it was already resolved
    /// (e.g. the countdown had just expired) or the id is unknown.
    /// </summary>
    public bool Resolve(string confirmId, ConfirmationOutcome outcome)
    {
        if (string.IsNullOrEmpty(confirmId)) return false;
        return Complete(confirmId, outcome, timedOut: false) is not null;
    }

    /// <summary>
    /// Deny and forget every pending confirmation. Used when the session stops so
    /// nothing is left in flight that could later proceed.
    /// </summary>
    public void CancelAllPending()
    {
        Pending[] snapshot;
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            snapshot = _pending.Values.ToArray();
            _pending.Clear();
        }

        foreach (Pending p in snapshot)
        {
            var result = new ConfirmationResult
            {
                Outcome = ConfirmationOutcome.Denied,
                TimedOut = false,
                Request = p.Request,
            };
            p.Cts?.Cancel();
            p.Cts?.Dispose();
            Resolved?.Invoke(result); // notify subscribers before releasing the waiter
            p.Tcs.TrySetResult(result);
        }
    }

    /// <summary>
    /// CJ-P1-2: the categories that may never ride the auto-proceed countdown.
    /// An unattended confirmation for a dangerous executable open, a credential
    /// entry or a payment is the exact failure mode the gate exists to prevent.
    /// </summary>
    private static bool NeverAutoProceeds(RiskCategory category) =>
        category is RiskCategory.OpenDangerous or RiskCategory.Credentials or RiskCategory.Pay;

    private async Task RunCountdownAsync(ConfirmationRequest request, CancellationToken ct)
    {
        try
        {
            await _delay(request.CountdownMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled because the user resolved first (no-op via idempotent Complete)
            // or because the caller's token fired (treat as a denial so the TCS completes).
            Complete(request.ConfirmId, ConfirmationOutcome.Denied, timedOut: false);
            return;
        }

        // The countdown elapsed without a user decision: apply the configured
        // posture. CJ-P1-2: OpenDangerous / Credentials / Pay NEVER auto-proceed,
        // even when CountdownAutoProceeds is set — an unattended .exe launch,
        // credential entry or payment must always require an explicit Allow.
        ConfirmationOutcome effective = _config.CountdownAutoProceeds && !NeverAutoProceeds(request.Category)
            ? ConfirmationOutcome.Allowed
            : ConfirmationOutcome.Denied;
        Complete(request.ConfirmId, effective, timedOut: true);
    }

    private ConfirmationResult? Complete(string confirmId, ConfirmationOutcome outcome, bool timedOut)
    {
        Pending? pending;
        lock (_gate)
        {
            if (!_pending.TryGetValue(confirmId, out pending)) return null; // already resolved
            _pending.Remove(confirmId);
        }

        var result = new ConfirmationResult
        {
            Outcome = outcome,
            TimedOut = timedOut,
            Request = pending.Request,
        };

        pending.Cts?.Cancel(); // stop the countdown delay (no-op if it already elapsed)
        pending.Cts?.Dispose();
        Resolved?.Invoke(result); // notify subscribers before releasing the waiter
        pending.Tcs.TrySetResult(result);
        return result;
    }

    /// <summary>
    /// Disposes the gate, cancelling and disposing any remaining pending CTS to prevent
    /// resource leaks. No further requests will be processed after disposal.
    /// </summary>
    public void Dispose()
    {
        Pending[] snapshot;
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            snapshot = _pending.Values.ToArray();
            _pending.Clear();
        }

        foreach (Pending p in snapshot)
        {
            p.Cts?.Cancel();
            p.Cts?.Dispose();
        }
    }

    private sealed class Pending
    {
        public ConfirmationRequest Request { get; }
        public TaskCompletionSource<ConfirmationResult> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource? Cts { get; set; }

        public Pending(ConfirmationRequest request) => Request = request;
    }
}