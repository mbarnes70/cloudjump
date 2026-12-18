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
    };
}