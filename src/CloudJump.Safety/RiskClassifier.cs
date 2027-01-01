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

        // Tier 2 (B): an <c>open</c> intent targeting a dangerous target
        // (mailto:, executable extensions, UNC, non-allowlisted scheme) forces
        // confirmation in every mode (QA finding F3).
        bool openDangerous = action == "open" && intent.Target is not null
            && IsDangerousOpenTarget(intent.Target, config);

        // A category is "live" when it matched AND the user has not turned its
        // confirmation off. Confirmation is required if ANY live category exists.
        bool sendLive = send && config.ConfirmBeforeSend;
        bool deleteLive = delete && config.ConfirmBeforeDelete;
        bool payLive = pay && config.ConfirmBeforePay;
        bool credLive = credentials && config.ConfirmBeforeCredentials;
        bool openDangerousLive = openDangerous && config.ConfirmBeforeOpenDangerous;

        bool needsConfirmation = sendLive || deleteLive || payLive || credLive || openDangerousLive;

        // Report the most-severe live category; fall back to the most-severe
        // matched category (even if its toggle is off) so the UI still knows
        // what the action was, for logging. For an open intent the dangerous
        // target is the dominant risk class (it is what drives the confirmation).
        RiskCategory category = RiskCategory.None;
        if (openDangerousLive) category = RiskCategory.OpenDangerous;
        else if (credLive) category = RiskCategory.Credentials;
        else if (payLive) category = RiskCategory.Pay;
        else if (deleteLive) category = RiskCategory.Delete;
        else if (sendLive) category = RiskCategory.Send;
        else if (openDangerous) category = RiskCategory.OpenDangerous;
        else if (credentials) category = RiskCategory.Credentials;
        else if (pay) category = RiskCategory.Pay;
        else if (delete) category = RiskCategory.Delete;
        else if (send) category = RiskCategory.Send;

        string? reason = BuildReason(category, needsConfirmation);
        if (category == RiskCategory.OpenDangerous && intent.Target is not null)
            reason = "dangerous open target: " +
                string.Join("; ", GetDangerousOpenTargetReasons(intent.Target, config));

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
        string[] actionTokens = Tokenize(action);
        foreach (string kw in keywords)
        {
            if (ContainsKeyword(actionTokens, kw))
            {
                matched = kw;
                return true;
            }
        }
        string[] tokens = Tokenize(haystack);
        foreach (string kw in keywords)
        {
            if (ContainsKeyword(tokens, kw))
            {
                matched = kw;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// CJ-P1-2: whole-word keyword matching. A keyword matches only when it
    /// appears as a complete word (single-word keywords) or complete phrase
    /// (multi-word keywords like "clear history") — never as a substring
    /// inside a longer word. This mirrors the proven InstantCmds pattern:
    /// whitespace tokenization + strip surrounding non-alphanumeric
    /// punctuation + whole-token comparison. Both inputs are already
    /// lowercased by <see cref="Normalize"/>, and the keyword sets are
    /// lowercase, so matching stays case-insensitive (behavior preserved).
    /// </summary>
    private static bool ContainsKeyword(string[] tokens, string keyword)
    {
        string[] kwWords = keyword.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (kwWords.Length == 0) return false;

        if (kwWords.Length == 1)
        {
            foreach (string token in tokens)
            {
                if (token == kwWords[0]) return true;
            }
            return false;
        }

        // Phrase keyword: require the words to appear consecutively.
        for (int i = 0; i + kwWords.Length <= tokens.Length; i++)
        {
            bool seq = true;
            for (int j = 0; j < kwWords.Length; j++)
            {
                if (tokens[i + j] != kwWords[j]) { seq = false; break; }
            }
            if (seq) return true;
        }
        return false;
    }

    /// <summary>
    /// Split <paramref name="s"/> (already lowercased) into whole-word tokens:
    /// split on whitespace, then strip surrounding non-alphanumeric
    /// punctuation ("pay," → "pay", "\"send\"" → "send"). Internal
    /// punctuation is preserved ("e-mail" stays "e-mail"). Empty tokens
    /// (pure-punctuation fragments) are dropped.
    /// </summary>
    private static string[] Tokenize(string s)
    {
        var tokens = new List<string>();
        foreach (string raw in s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int start = 0, end = raw.Length;
            while (start < end && !char.IsLetterOrDigit(raw[start])) start++;
            while (end > start && !char.IsLetterOrDigit(raw[end - 1])) end--;
            if (end > start) tokens.Add(raw[start..end]);
        }
        return tokens.ToArray();
    }

    private static string? BuildReason(RiskCategory category, bool needsConfirmation) => category switch
    {
        RiskCategory.Credentials => needsConfirmation ? "credential entry" : "credential entry (confirmation disabled)",
        RiskCategory.Pay => needsConfirmation ? "purchase/payment" : "purchase/payment (confirmation disabled)",
        RiskCategory.Delete => needsConfirmation ? "delete" : "delete (confirmation disabled)",
        RiskCategory.Send => needsConfirmation ? "outbound message" : "outbound message (confirmation disabled)",
        RiskCategory.OpenDangerous => needsConfirmation
            ? "dangerous open target"
            : "dangerous open target (confirmation disabled)",
        _ => null,
    };

    private static string? JoinReasons(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a)) return b;
        if (string.IsNullOrEmpty(b)) return a;
        return a + "; " + b;
    }

    private static string Normalize(string? s) => (s ?? string.Empty).Trim().ToLowerInvariant();

    // ---- Open-target validation (Tier 2, option B — QA finding F3) -----------

    /// <summary>
    /// Extensions that make a non-URL open target dangerous: ShellExecute would
    /// launch the executable, run the script, or follow the shortcut target.
    /// Compared case-insensitively against the last path segment.
    /// </summary>
    public static readonly string[] DangerousOpenExtensions =
    [
        ".exe", ".bat", ".cmd", ".ps1", ".msi", ".lnk",
        // CJ-P1-11: ShellExecute launches all of these too, so an open with
        // no confirmation was possible before this list was widened.
        ".com", ".scr", ".pif", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".cpl", ".msc", ".reg", ".jar", ".url", ".appref-ms",
        ".application", ".msix", ".appx", ".psm1", ".inf",
    ];

    /// <summary>
    /// CJ-P1-11: bare interpreter/launcher names (no extension) that
    /// ShellExecute resolves through PATH and runs as code. A bare
    /// <c>powershell</c> or <c>mshta</c> open previously bypassed the
    /// extension check entirely.
    /// </summary>
    public static readonly HashSet<string> DangerousBareNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "cmd", "mshta", "wscript", "regsvr32", "rundll32",
    };

    /// <summary>
    /// Detect whether <paramref name="target"/> is a dangerous <c>open</c>
    /// target (Tier 2, option B): <c>mailto:</c> (exfil), a UNC path
    /// (credential harvest), an executable/script/shortcut extension, or a
    /// URI scheme not in <paramref name="config"/>.'s allowlist. Non-URI
    /// strings (app names, folders, plain file paths) are dangerous only by
    /// extension or UNC shape.
    /// </summary>
    /// <remarks>
    /// Detection only — it never rejects. The caller routes a positive result
    /// to forced confirmation (see <see cref="SafetyConfig.ConfirmBeforeOpenDangerous"/>),
    /// so a user can still confirm a legitimate e.g. <c>.lnk</c> open.
    /// </remarks>
    public static bool IsDangerousOpenTarget(string target, SafetyConfig config)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(config);

        if (target.Length == 0) return false;
        string lowered = target.Trim().ToLowerInvariant();

        // 1. mailto: — the classic exfil vector, always dangerous regardless of allowlist.
        if (StartsMailto(lowered)) return true;

        // 2. UNC path (\\server\share) — SMB auth to an attacker-controlled host.
        //    The forward-slash form (//host/share) reaches the same Win32 layer
        //    after normalization, so it is dangerous too (CJ-P1-11).
        if (target.StartsWith("\\\\", StringComparison.Ordinal)) return true;
        if (lowered.StartsWith("//", StringComparison.Ordinal)) return true;

        // 3./4. URI-aware checks. Uri.TryCreate maps drive-letter paths to
        //    file:/// URIs, so this covers local paths, file: URLs, web URLs
        //    and custom schemes uniformly. Non-URIs (bare app names) fall
        //    through to the plain-path branch at the end.
        if (Uri.TryCreate(target.Trim(), UriKind.Absolute, out Uri? uri))
        {
            string scheme = uri.Scheme.ToLowerInvariant();
            if (scheme == "file")
            {
                // file://host/share — a remote SMB location hidden inside an
                // allowlisted scheme (CJ-P1-11). file:///C:/... is local.
                if (!string.IsNullOrEmpty(uri.Host)) return true;
                string localPath = uri.AbsolutePath;
                return HasDangerousExtension(localPath) || IsDangerousBareName(localPath);
            }

            // For other URLs the extension must come from the URI *path*,
            // never the raw string: Path.GetExtension("…/x.exe?a=1") returns
            // ".exe?a=1" and would miss the payload (CJ-P1-11).
            if (HasDangerousExtension(uri.AbsolutePath)) return true;

            // A URI with a scheme not on the allowlist (custom protocol
            // handler, javascript:, data:, ftp:, ...).
            return !config.AllowedOpenSchemes.Contains(scheme);
        }

        // Plain path / bare app name (normalized: trailing dots and spaces are
        // stripped by Windows before execution, so "evil.exe." must not look
        // extension-less — CJ-P1-11).
        string normalized = NormalizeLocalTarget(target);
        return HasDangerousExtension(normalized) || IsDangerousBareName(normalized);
    }

    /// <summary>
    /// The dangerous open-target reasons found in <paramref name="target"/>,
    /// empty when the target is clean. Exposed separately so the confirmation
    /// prompt and audit log can say *why* a target was flagged.
    /// </summary>
    public static IReadOnlyList<string> GetDangerousOpenTargetReasons(string target, SafetyConfig config)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(config);

        var reasons = new List<string>();
        string lowered = target.Trim().ToLowerInvariant();
        if (StartsMailto(lowered)) reasons.Add("mailto: (outbound email / exfil)");
        if (target.StartsWith("\\\\", StringComparison.Ordinal))
            reasons.Add("UNC path (SMB credential exposure)");
        else if (lowered.StartsWith("//", StringComparison.Ordinal))
            reasons.Add("UNC path via forward slashes (SMB credential exposure)");

        if (Uri.TryCreate(target.Trim(), UriKind.Absolute, out Uri? uri))
        {
            string scheme = uri.Scheme.ToLowerInvariant();
            if (scheme == "file")
            {
                if (!string.IsNullOrEmpty(uri.Host))
                    reasons.Add("file:// host (remote share / SMB credential exposure)");
                else if (HasDangerousExtension(uri.AbsolutePath))
                    reasons.Add($"executable/script extension {Path.GetExtension(uri.AbsolutePath).ToLowerInvariant()}");
                else if (IsDangerousBareName(uri.AbsolutePath))
                    reasons.Add($"LOLBin interpreter name '{BareNameOf(uri.AbsolutePath)}'");
            }
            else
            {
                if (HasDangerousExtension(uri.AbsolutePath))
                    reasons.Add($"executable/script extension {Path.GetExtension(uri.AbsolutePath).ToLowerInvariant()}");
                if (!config.AllowedOpenSchemes.Contains(scheme))
                    reasons.Add($"scheme '{scheme}' not in allowlist");
            }
            return reasons;
        }

        string normalized = NormalizeLocalTarget(target);
        if (HasDangerousExtension(normalized))
        {
            string ext = Path.GetExtension(normalized).ToLowerInvariant();
            reasons.Add($"executable/script extension {ext}");
        }
        else if (IsDangerousBareName(normalized))
        {
            reasons.Add($"LOLBin interpreter name '{BareNameOf(normalized)}'");
        }
        return reasons;
    }

    /// <summary>
    /// Detect (option D) characters in <paramref name="target"/> that must
    /// never reach ShellExecute: control characters (<c>\u0000–\u001F</c>),
    /// embedded quotes, backticks, and the shell command-separator /
    /// substitution metacharacters. The caller rejects a target with any
    /// offenders; empty list = clean. Note: parentheses and angle brackets
    /// are NOT offenders — legitimate Windows paths and URL queries contain
    /// them (e.g. "Program Files (x86)").
    /// </summary>
    public static IReadOnlyList<char> GetMalformedOpenTargetChars(string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var offenders = new List<char>();
        foreach (char c in target)
        {
            if (char.IsControl(c) || c is '"' or '\'' or '`' or '&' or '|' or ';' or '$')
                offenders.Add(c);
        }
        return offenders;
    }

    private static bool HasDangerousExtension(string target)
    {
        // Path.GetExtension scans the whole string for the last '.' segment,
        // which is exactly what we want for both plain paths
        // (C:\Windows\System32\cmd.exe → .exe) and URLs (https://x/payload.exe).
        // Bare app names ("notepad", "calc") yield an empty extension → safe.
        string ext = Path.GetExtension(NormalizeLocalTarget(target)).ToLowerInvariant();
        foreach (string dangerous in DangerousOpenExtensions)
        {
            if (ext == dangerous) return true;
        }
        return false;
    }

    /// <summary>
    /// CJ-P1-11: normalize a local target the way Windows will interpret it —
    /// trailing dots and spaces are stripped by the OS before execution, so
    /// "evil.exe." or "evil.exe " must not look extension-less.
    /// </summary>
    private static string NormalizeLocalTarget(string target) => target.Trim().TrimEnd('.', ' ');

    /// <summary>
    /// CJ-P1-11: bare LOLBin detection. True when the (normalized) target has
    /// no extension and its final path segment is a known interpreter/launcher
    /// name that ShellExecute would resolve through PATH and run as code.
    /// </summary>
    private static bool IsDangerousBareName(string target)
    {
        string normalized = NormalizeLocalTarget(target);
        if (Path.HasExtension(normalized)) return false;
        return DangerousBareNames.Contains(BareNameOf(normalized));
    }

    private static string BareNameOf(string path)
    {
        int cut = path.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? path[(cut + 1)..] : path;
    }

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