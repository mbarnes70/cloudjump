namespace CloudJump.Input;

/// <summary>
/// Decision from the safety gate. The gate may VETO any action; when vetoed,
/// InputService must not touch the screen in any way.
/// </summary>
public sealed record GateDecision
{
    public required bool Allowed { get; init; }
    public string? Reason { get; init; }

    public static GateDecision Allow() => new() { Allowed = true };

    public static GateDecision Veto(string reason) => new() { Allowed = false, Reason = reason };
}

/// <summary>
/// ISafetyGate-style veto contract (DESIGN.md §9: the confirmation gate is
/// client-side code). P2-3 (SafetyService) owns the implementation; this
/// project only consumes the decision and never acts on a veto.
/// </summary>
public interface IActionGate
{
    GateDecision Decide(InputRequest request);
}

/// <summary>
/// Always-allow gate for tests and for callers that run without a safety
/// layer wired up yet (the app still defaults to dry-run before this is used).
/// </summary>
public sealed class PermissiveGate : IActionGate
{
    public GateDecision Decide(InputRequest request) => GateDecision.Allow();
}
