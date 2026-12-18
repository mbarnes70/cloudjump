using CloudJump.Core.Settings;

namespace CloudJump.Safety;

/// <summary>
/// Decides whether an observed raw input event is a user <i>takeover</i> — i.e.
/// the user grabbing control while the agent is acting, which must stop the
/// current batch (DESIGN.md §6.4: "user mouse/keyboard activity during a command
/// batch stops the batch"). Pure and stateless; the caller supplies the mode and
/// whether a batch is active.
/// </summary>
/// <remarks>
/// Takeover only applies in <see cref="SessionMode.Drive"/> while a batch is in
/// flight — Background/Guide sessions never move real input, and DryRun posts
/// nothing, so there is nothing to take over from. The agent's own synthetic
/// input is filtered out by matching its <c>dwExtraInfo</c> tag.
/// </remarks>
public sealed class TakeoverPolicy
{
    private readonly long? _ourTag;

    /// <param name="ourTag">
    /// The <c>dwExtraInfo</c> tag stamped on the agent's own synthetic input
    /// (InputService stamps every SendInput record). Events carrying this tag are
    /// the agent's, not the user's, and never count as takeover. When <c>null</c>,
    /// no self-filtering happens — the caller must then suppress events during its
    /// own sends by other means.
    /// </param>
    public TakeoverPolicy(uint? ourTag = null)
    {
        _ourTag = ourTag.HasValue ? unchecked((long)ourTag.Value) : null;
    }

    /// <summary>True when takeover detection is meaningful in <paramref name="mode"/> (Drive only).</summary>
    public static bool ModeAllowsTakeover(SessionMode mode) => mode == SessionMode.Drive;

    /// <summary>
    /// Decide whether <paramref name="e"/> is a user takeover. Returns <c>true</c>
    /// only when takeover applies (Drive), a batch is active, the event is not the
    /// agent's own tagged input, and the event kind counts as user activity.
    /// </summary>
    public bool IsTakeover(SessionMode mode, bool batchActive, RawInputEvent e)
    {
        if (!ModeAllowsTakeover(mode)) return false;
        if (!batchActive) return false;
        if (_ourTag.HasValue && e.ExtraInfo.ToInt64() == _ourTag.Value) return false; // our own input
        return CountsAsActivity(e.Kind);
    }

    /// <summary>
    /// Which event kinds count as a takeover signal. Key/mouse <i>down</i>, move,
    /// and wheel are intent; pure releases (key-up / mouse-up) are ambiguous and
    /// are not treated as takeover on their own.
    /// </summary>
    private static bool CountsAsActivity(RawInputKind kind) => kind switch
    {
        RawInputKind.KeyDown => true,
        RawInputKind.MouseDown => true,
        RawInputKind.MouseMove => true,
        RawInputKind.Wheel => true,
        _ => false,
    };
}