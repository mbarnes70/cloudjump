namespace CloudJump.Safety;

/// <summary>
/// Deterministic, offline, zero-dependency risk floor (DESIGN.md §9). This is
/// the model-down safety net: even if every provider is unreachable, keyword
/// matching still forces a confirmation on the obvious danger classes. A model
/// advisor may only <i>add</i> to this — it can never clear a flag here.
/// </summary>
/// <remarks>
/// The keyword sets are intentionally broad (over- rather than under-flagging):
/// a false confirmation is a mild annoyance, a missed one is the failure mode
/// this layer exists to prevent.
/// </remarks>
public static class RiskClassifier
{
    /// <summary>Classify <paramref name="intent"/> against the user's <paramref name="config"/>.</summary>
    public static RiskAssessment Classify(ActionIntent intent, SafetyConfig config)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(config);

        string action = Normalize(intent.Action);
        string text = Normalize(intent.Text);
        string target = Normalize(intent.Target);
        string detail = Normalize(intent.Detail);

        // The haystack the keyword scan runs over: action + target + detail + text.
        string haystack = string.Join(' ', action, target, detail, text);

        bool send = Matches(action, haystack, SendKeywords, out _) || StartsMailto(target);
        bool delete = Matches(action, haystack, DeleteKeywords, out _);
        bool pay = Matches(action, haystack, PayKeywords, out _);
        bool credentials = Matches(action, haystack, CredentialKeywords, out _);

        // A category is "live" when it matched AND the user has not turned its
        // confirmation off. Confirmation is required if ANY live category exists.
        bool sendLive = send && config.ConfirmBeforeSend;
        bool deleteLive = delete && config.ConfirmBeforeDelete;
        bool payLive = pay && config.ConfirmBeforePay;
        bool credLive = credentials && config.ConfirmBeforeCredentials;

        bool needsConfirmation = sendLive || deleteLive || payLive || credLive;

        // Report the most-severe live category; fall back to the most-severe
        // matched category (even if its toggle is off) so the UI still knows
        // what the action was, for logging.
        RiskCategory category = RiskCategory.None;
        if (credLive) category = RiskCategory.Credentials;
        else if (payLive) category = RiskCategory.Pay;
        else if (deleteLive) category = RiskCategory.Delete;
        else if (sendLive) category = RiskCategory.Send;
        else if (credentials) category = RiskCategory.Credentials;
        else if (pay) category = RiskCategory.Pay;
        else if (delete) category = RiskCategory.Delete;
        else if (send) category = RiskCategory.Send;

        string? reason = BuildReason(category, needsConfirmation);

        return new RiskAssessment
        {
            Category = category,
            NeedsConfirmation = needsConfirmation,
            Reason = reason,
            Source = "heuristic",
        };
    }

    /// <summary>
    /// Merge the heuristic floor with an optional advisor opinion so that a
    /// decider can only ADD caution (DESIGN.md §9). If either flags a risk, the
    /// merged result flags a risk; otherwise the heuristic result is kept for
    /// provenance.
    /// </summary>
    public static RiskAssessment Merge(RiskAssessment heuristic, RiskAssessment? advisor)
    {
        ArgumentNullException.ThrowIfNull(heuristic);
        if (advisor is null) return heuristic;

        if (!heuristic.NeedsConfirmation && !advisor.NeedsConfirmation)
            return heuristic; // neither flags → keep heuristic (provenance)

        RiskAssessment risky = advisor.NeedsConfirmation ? advisor : heuristic;
        string source = heuristic.Source == advisor.Source
            ? heuristic.Source
            : heuristic.Source + "+" + advisor.Source;

        return new RiskAssessment
        {
            Category = advisor.Category != RiskCategory.None ? advisor.Category : heuristic.Category,
            NeedsConfirmation = true,
            Reason = JoinReasons(heuristic.Reason, advisor.Reason),
            Source = source,
        };
    }

    private static bool StartsMailto(string target) => target.StartsWith("mailto:", StringComparison.Ordinal);

    private static bool Matches(string action, string haystack, string[] keywords, out string matched)
    {
        matched = string.Empty;
        // The action verb itself is the strongest signal; check it first.
        foreach (string kw in keywords)
        {
            if (action.Contains(kw, StringComparison.Ordinal))
            {
                matched = kw;
                return true;
            }
        }
        foreach (string kw in keywords)
        {
            if (haystack.Contains(kw, StringComparison.Ordinal))
            {
                matched = kw;
                return true;
            }
        }
        return false;
    }

    private static string? BuildReason(RiskCategory category, bool needsConfirmation) => category switch
    {
        RiskCategory.Credentials => needsConfirmation ? "credential entry" : "credential entry (confirmation disabled)",
        RiskCategory.Pay => needsConfirmation ? "purchase/payment" : "purchase/payment (confirmation disabled)",
        RiskCategory.Delete => needsConfirmation ? "delete" : "delete (confirmation disabled)",
        RiskCategory.Send => needsConfirmation ? "outbound message" : "outbound message (confirmation disabled)",
        _ => null,
    };

    private static string? JoinReasons(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a)) return b;
        if (string.IsNullOrEmpty(b)) return a;
        return a + "; " + b;
    }

    private static string Normalize(string? s) => (s ?? string.Empty).Trim().ToLowerInvariant();

    // Keyword sets. Broad on purpose — see the class remarks.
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