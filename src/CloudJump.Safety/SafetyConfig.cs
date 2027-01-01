namespace CloudJump.Safety;

/// <summary>
/// User-tunable safety policy (DESIGN.md §6.4 / §9). Every knob here can only
/// make the gate <b>more</b> cautious — the single exception is
/// <see cref="CountdownAutoProceeds"/>, which is a documented UX posture rather
/// than a loosening of a rule. The confirmation rules default to ON so a fresh
/// install is safe before the user has touched any settings.
/// </summary>
public sealed class SafetyConfig
{
    /// <summary>Require confirmation before an outbound message / email is sent.</summary>
    public bool ConfirmBeforeSend { get; set; } = true;

    /// <summary>Require confirmation before anything is deleted.</summary>
    public bool ConfirmBeforeDelete { get; set; } = true;

    /// <summary>Require confirmation before a purchase / payment is made.</summary>
    public bool ConfirmBeforePay { get; set; } = true;

    /// <summary>Require confirmation before credentials are entered.</summary>
    public bool ConfirmBeforeCredentials { get; set; } = true;

    /// <summary>
    /// Duration of the confirmation countdown pill in milliseconds. DESIGN.md
    /// §4.2 documents "Send in 30 s — Cancel / Now", so the default is 30 s.
    /// </summary>
    public int ConfirmationCountdownMs { get; set; } = 30_000;

    /// <summary>
    /// When <c>true</c>, the countdown is a <i>cancellation window</i>: if the
    /// user does nothing, the action proceeds ("Send in 30 s"). When
    /// <c>false</c>, a risky action waits for an explicit Allow and is Denied on
    /// timeout. Default <c>true</c> matches the documented UX.
    /// </summary>
    /// <remarks>
    /// CJ-P1-2: this knob can never loosen <see cref="RiskCategory.OpenDangerous"/>,
    /// <see cref="RiskCategory.Credentials"/> or <see cref="RiskCategory.Pay"/> —
    /// those categories are hard-coded to Deny on countdown expiry regardless of
    /// this setting (see <c>ConfirmationGate</c>).
    /// </remarks>
    public bool CountdownAutoProceeds { get; set; } = true;

    /// <summary>Two Esc keydowns within this window trigger the kill switch.</summary>
    public int EscTwiceWindowMs { get; set; } = 1_000;

    /// <summary>
    /// Drive mode requires this explicit opt-in before any real input is
    /// injected. Matches DESIGN.md §6.3 ("Drive is explicit opt-in").
    /// </summary>
    public bool DriveOptIn { get; set; }

    /// <summary>Enable takeover detection: user input stops a Drive batch.</summary>
    public bool TakeoverEnabled { get; set; } = true;

    /// <summary>
    /// Enable the low-level hook kill switch (Esc twice). When enabled but the
    /// hooks cannot be installed, the session fails closed (it stops) rather
    /// than running without its emergency brake.
    /// </summary>
    public bool KillSwitchEnabled { get; set; } = true;

    /// <summary>Return an independent copy (used when handing config to a worker).</summary>
    public SafetyConfig Clone() => new()
    {
        ConfirmBeforeSend = ConfirmBeforeSend,
        ConfirmBeforeDelete = ConfirmBeforeDelete,
        ConfirmBeforePay = ConfirmBeforePay,
        ConfirmBeforeCredentials = ConfirmBeforeCredentials,
        ConfirmationCountdownMs = ConfirmationCountdownMs,
        CountdownAutoProceeds = CountdownAutoProceeds,
        EscTwiceWindowMs = EscTwiceWindowMs,
        DriveOptIn = DriveOptIn,
        TakeoverEnabled = TakeoverEnabled,
        KillSwitchEnabled = KillSwitchEnabled,
        ConfirmBeforeOpenDangerous = ConfirmBeforeOpenDangerous,
        AllowedOpenSchemes = new HashSet<string>(AllowedOpenSchemes, AllowedOpenSchemes.Comparer),
        RejectMalformedOpenTargets = RejectMalformedOpenTargets,
        OpenAuditSink = OpenAuditSink,
    };

    // ---- Open-target validation (Tier 2 — QA finding F3) ----------------------

    /// <summary>
    /// Require confirmation before an <c>open</c> action launches a dangerous
    /// target (<c>mailto:</c>, executable/script/shortcut extensions, UNC paths,
    /// non-allowlisted schemes). Default <c>true</c>: a fresh install is safe
    /// before the user has touched any settings.
    /// </summary>
    public bool ConfirmBeforeOpenDangerous { get; set; } = true;

    /// <summary>
    /// URI schemes permitted for <c>open</c> without dangerous-target
    /// confirmation. Extendable per install (e.g. add a corporate
    /// <c>teams</c> scheme); compared case-insensitively. Non-allowlisted
    /// schemes are routed to dangerous-target confirmation, not hard-rejected.
    /// </summary>
    public HashSet<string> AllowedOpenSchemes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "file", "ms-settings",
    };

    /// <summary>
    /// Reject open targets containing control characters, embedded quotes,
    /// backticks, or shell metacharacters before any processing (Tier 2,
    /// option D). Defense in depth: <c>ShellExecute</c> parses the FileName
    /// string and no Arguments are ever passed.
    /// </summary>
    public bool RejectMalformedOpenTargets { get; set; } = true;

    /// <summary>
    /// Optional structured audit sink (Tier 2, option E). Invoked with one
    /// <see cref="OpenAuditRecord"/> per <c>open</c> execution, immediately
    /// before launch (or before a veto/reject). May be null — open still works,
    /// just without the audit trail.
    /// </summary>
    public Action<OpenAuditRecord>? OpenAuditSink { get; set; }
}