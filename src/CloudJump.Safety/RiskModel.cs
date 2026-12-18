namespace CloudJump.Safety;

/// <summary>
/// What the planner intends to do, expressed in risk-classification terms.
/// This is the input to the risk classifier and the optional advisor; it is
/// deliberately decoupled from the low-level <see cref="CloudJump.Input.InputRequest"/>
/// so the safety layer can assess intent <i>before</i> an input request exists.
/// </summary>
/// <param name="Action">The verb / action name (e.g. "send", "delete", "pay").</param>
/// <param name="Text">Text that would be typed or sent, if any.</param>
/// <param name="Target">The target element / window / field description, if any.</param>
/// <param name="Detail">Free-form extra context the planner wants considered.</param>
public sealed record ActionIntent(string Action, string? Text = null, string? Target = null, string? Detail = null);

/// <summary>
/// The risk class of an action. These line up with the confirmation kinds in the
/// wire protocol's <c>ConfirmRequestPayload</c> so the UI can render a matching prompt.
/// </summary>
public enum RiskCategory
{
    /// <summary>Nothing risky detected; no confirmation needed.</summary>
    None,

    /// <summary>An outbound message / email / post would be sent.</summary>
    Send,

    /// <summary>Something would be deleted / removed / uninstalled.</summary>
    Delete,

    /// <summary>A purchase / payment would be made.</summary>
    Pay,

    /// <summary>Credentials (password / OTP / token) would be entered.</summary>
    Credentials,
}

/// <summary>
/// The outcome of assessing one <see cref="ActionIntent"/>. Produced by the
/// heuristic floor and optionally merged with an advisor's opinion.
/// </summary>
public sealed record RiskAssessment
{
    /// <summary>The detected risk class.</summary>
    public RiskCategory Category { get; init; }

    /// <summary>True when the action must be confirmed before it runs.</summary>
    public bool NeedsConfirmation { get; init; }

    /// <summary>Human-readable explanation of why (shown in the confirm pill / log).</summary>
    public string? Reason { get; init; }

    /// <summary>Which layer produced this assessment (for audit / telemetry).</summary>
    public string Source { get; init; } = "heuristic";

    /// <summary>A clean assessment: no risk, no confirmation.</summary>
    public static RiskAssessment Clear { get; } = new()
    {
        Category = RiskCategory.None,
        NeedsConfirmation = false,
        Source = "heuristic",
    };
}

/// <summary>
/// Optional additive risk advisor — e.g. a model-backed decider that can flag
/// subtleties the keyword floor misses (DESIGN.md §9: the model "can only add
/// caution"). Implementations must never <i>clear</i> a risk the heuristic
/// already flagged; the merge in <see cref="RiskClassifier"/> enforces that.
/// </summary>
public interface IRiskAdvisor
{
    /// <summary>
    /// Return an opinion on <paramref name="intent"/>, or <c>null</c> to abstain.
    /// Must be quick and must not throw for the happy path; a throwing advisor is
    /// treated as abstention by the caller so the gate never weakens on error.
    /// </summary>
    Task<RiskAssessment?> AdviseAsync(ActionIntent intent, CancellationToken ct = default);
}