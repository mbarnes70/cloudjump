using CloudJump.Safety;

namespace CloudJump.Brain.Decider;

/// <summary>
/// Adapter that bridges the Decider's bounded <see cref="RiskyQuestion"/> /
/// <see cref="RiskyAnswer"/> vocabulary into the Safety layer's
/// <see cref="IRiskAdvisor"/> contract (DESIGN §6.4 / §9).
/// <para>
/// <b>Additive caution only.</b> The adapter never produces an assessment that
/// could clear a flag the heuristic classifier or the user already set:
/// </para>
/// <list type="bullet">
/// <item>When the brain flags the action as risky, the adapter returns an
/// assessment with <see cref="RiskAssessment.NeedsConfirmation"/> = true —
/// merged via <see cref="RiskClassifier.Merge"/>, this can only raise the
/// risk floor, never lower it.</item>
/// <item>When the brain answers "safe" (or abstains), the adapter returns
/// <c>null</c> — the merge contract treats null as abstention and keeps the
/// heuristic result untouched. The adapter therefore has no code path that
/// clears <see cref="RiskAssessment.NeedsConfirmation"/>.</item>
/// <item><b>Fail-closed.</b> A disabled brain, a timeout, an unreachable
/// provider, a malformed/wrong-typed answer, or any other exception is
/// treated as abstention (null): the gate falls back to the heuristic floor
/// and is never weakened by an error.</item>
/// </list>
/// <para>
/// Wiring seam: pass this advisor to
/// <c>new SafetyService(..., riskAdvisor: new DeciderRiskAdvisor(deciderChain))</c>.
/// <see cref="SafetyService"/> already merges the advisor's opinion with the
/// heuristic classification via <see cref="RiskClassifier.Merge"/>.
/// </para>
/// </summary>
public sealed class DeciderRiskAdvisor : IRiskAdvisor
{
    private readonly IDecider? _decider;
    private readonly bool _enabled;
    private readonly int _timeoutMilliseconds;

    /// <summary>
    /// Creates the advisor. A null <paramref name="decider"/> (or
    /// <paramref name="enabled"/> = false) disables it: every call abstains.
    /// </summary>
    /// <param name="decider">The decider (usually a <see cref="DeciderChain"/>).</param>
    /// <param name="enabled">False = the brain is off; the advisor always abstains.</param>
    /// <param name="timeoutMilliseconds">Hard cap on one advise call; a timeout is
    /// treated as abstention (never lowers risk). The decider chain applies its
    /// own per-hop timeouts too — this is the adapter's own fail-closed backstop.</param>
    public DeciderRiskAdvisor(IDecider? decider, bool enabled = true, int timeoutMilliseconds = 2000)
    {
        _decider = decider;
        _enabled = enabled;
        if (timeoutMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds), timeoutMilliseconds, "Must be > 0.");
        _timeoutMilliseconds = timeoutMilliseconds;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Never throws for operational failures: every failure mode returns null
    /// (abstain), which leaves the heuristic floor untouched on merge.
    /// </remarks>
    public async Task<RiskAssessment?> AdviseAsync(ActionIntent intent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(intent);

        if (!_enabled || _decider is null)
            return null; // disabled / offline → no-op (abstain, never lowers risk)

        var question = ToRiskyQuestion(intent);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeoutMilliseconds);
            // WaitAsync (not a bare await): if the decider's task never completes
            // (hung provider), the linked CTS still throws OCE — the timeout backstop
            // must work even when the underlying await would never resume.
            var answer = await _decider.AskAsync(question, cts.Token).WaitAsync(cts.Token);

            // Malformed / wrong-typed answer → cannot assess → abstain.
            if (answer is not RiskyAnswer risky)
                return null;

            // A "safe" opinion must not clear risk that the classifier or the user
            // flagged — null abstains and Merge keeps the existing assessment.
            if (!risky.IsRisky)
                return null;

            return BuildAssessment(intent, risky);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // adapter timeout → cannot assess → abstain
        }
        catch (Exception)
        {
            // Provider down, malformed JSON, wrong answer type, unexpected bug —
            // all are "cannot assess". Abstain: the gate must never weaken on error.
            return null;
        }
    }

    private RiskAssessment BuildAssessment(ActionIntent intent, RiskyAnswer risky)
    {
        RiskCategory category = InferCategory(intent);
        return new RiskAssessment
        {
            // None is fine here: RiskClassifier.Merge keeps the heuristic's
            // category when the advisor's is None (additive caution, provenance kept).
            Category = category,
            NeedsConfirmation = true,
            Reason = string.IsNullOrWhiteSpace(risky.Reason) ? "brain flagged as risky" : risky.Reason,
            Source = $"brain:{_decider!.Name}",
        };
    }

    /// <summary>Maps an <see cref="ActionIntent"/> onto the decider's risk question.</summary>
    internal static RiskyQuestion ToRiskyQuestion(ActionIntent intent)
    {
        string step = string.Join(' ', new[] { intent.Action, intent.Target }.Where(s => !string.IsNullOrWhiteSpace(s)));
        string? context = string.IsNullOrWhiteSpace(intent.Text) && string.IsNullOrWhiteSpace(intent.Detail)
            ? null
            : string.Join(' ', new[] { intent.Text, intent.Detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new RiskyQuestion(step, context);
    }

    /// <summary>
    /// Best-effort category guess from the intent's own words, so the confirm
    /// pill can name the risk class. Broad on purpose (mirroring the Safety
    /// floor's philosophy: over-flag beats under-flag). Returns
    /// <see cref="RiskCategory.None"/> when nothing matches — which is safe,
    /// because <see cref="RiskClassifier.Merge"/> keeps the heuristic's
    /// category in that case.
    /// </summary>
    internal static RiskCategory InferCategory(ActionIntent intent)
    {
        string haystack = string.Join(' ',
            (intent.Action ?? string.Empty),
            (intent.Target ?? string.Empty),
            (intent.Detail ?? string.Empty),
            (intent.Text ?? string.Empty)).ToLowerInvariant();

        if (ContainsAny(haystack, CredentialKeywords)) return RiskCategory.Credentials;
        if (ContainsAny(haystack, PayKeywords)) return RiskCategory.Pay;
        if (ContainsAny(haystack, DeleteKeywords)) return RiskCategory.Delete;
        if (ContainsAny(haystack, SendKeywords)) return RiskCategory.Send;
        return RiskCategory.None;
    }

    private static bool ContainsAny(string haystack, string[] keywords)
    {
        foreach (string kw in keywords)
        {
            if (haystack.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // Category hints. Kept in the adapter (not the decider) because the decider's
    // answer schema is a bounded bool + reason — no room for a category field.
    private static readonly string[] SendKeywords =
    [
        "send", "email", "e-mail", "message", "reply", "respond", "post", "tweet",
        "share", "broadcast", "publish", "whatsapp", "sms", "mail",
    ];

    private static readonly string[] DeleteKeywords =
    [
        "delete", "remove", "erase", "trash", "uninstall", "wipe", "discard",
        "clear history", "clear cache", "drop",
    ];

    private static readonly string[] PayKeywords =
    [
        "pay", "payment", "purchase", "buy", "checkout", "order", "donate",
        "subscribe", "subscription", "billing", "invoice", "transact",
    ];

    private static readonly string[] CredentialKeywords =
    [
        "password", "passwd", "passcode", "credential", "login", "log in", "sign in",
        "signin", "logon", "2fa", "otp", "one-time code", "one time code",
        "security code", "verification code", "token", "secret", "api key", "apikey",
    ];
}
