/// <summary>
/// The enforcement point for the capture exclusion policy (DESIGN.md §6.1 / §9).
/// Every frame the capture pipeline emits MUST pass through this gate; a refused
/// frame is dropped BEFORE encoding and never leaves the CloudJump process.
/// </summary>
/// <remarks>
/// DEFERRED (private-mode seam, Phase 4): full per-window compositing — capturing
/// only the target app's windows onto black (see IPrivateModeCompositor). This chunk
/// provides identity + policy consultation + hard refusals; the compositor plugs in
/// at the same seam once per-window capture exists.
/// </remarks>
namespace CloudJump.Capture;

using System;
using System.Threading.Tasks;

/// <summary>
/// DEFERRED seam for private-mode per-window compositing (DESIGN.md §6.1, §9, Phase 4):
/// when implemented, a compositor masks everything but the target app's windows to
/// black BEFORE any frame is encoded or emitted. Not yet implemented — full-screen
/// (Desktop-kind) frames pass through unchanged in this chunk.
/// </summary>
public interface IPrivateModeCompositor
{
    /// <summary>
    /// Composites the frame down to only the target app's windows on black.
    /// Returns null if nothing of the target app remains (frame should be dropped).
    /// TODO(Phase 4): implement per-window capture + compositing; wire into
    /// CapturePolicyGate before the encode/emit step.
    /// </summary>
    Task<FrameData?> CompositeAsync(FrameData frame, CaptureSourceContext source);
}

/// <summary>
/// Static policy decision used by both real capture sources and the pipeline gate.
/// Order of evaluation (fail-closed, over-refuse): hard refusals first, then the
/// user policy. A null policy means permissive (default constructor paths); frames
/// without any source identity are legacy full-desktop frames and are allowed here.
/// </summary>
public static class CapturePolicyGate
{
    /// <summary>
    /// Returns true if a frame with the given source may be encoded and emitted.
    /// Consults HardRefusals ALWAYS (independent of the user policy), then the policy.
    /// </summary>
    public static bool ShouldEmit(ICapturePolicy? policy, CaptureSourceContext? source)
    {
        if (source == null)
        {
            // Legacy frame without attribution (full-desktop GDI path before identity
            // existed). The Desktop path carries a Desktop-kind context, so a null
            // Source only comes from pre-policy producers/tests.
            return true;
        }

        // Hard refusal first: user policy can never override this (fail-closed).
        if (HardRefusals.IsRefused(source.ProcessName))
        {
            return false;
        }

        if (policy == null)
        {
            return true;
        }

        return policy.ShouldCapture(source.ProcessName);
    }
}

/// <summary>
/// IFrameSource decorator that enforces the capture policy on every frame before it
/// reaches any downstream consumer (change-gating, encode/emit, network). Refused
/// frames are dropped, never emitted. Wire this around any frame source whose frames
/// carry a CaptureSourceContext.
/// </summary>
public sealed class PolicyGateFrameSource : IFrameSource
{
    private readonly IFrameSource _inner;
    private readonly ICapturePolicy? _policy;

    /// <summary>Number of frames dropped by this gate (diagnostics only).</summary>
    public long RefusedFrameCount { get; private set; }

    /// <summary>Wraps a frame source with the policy gate.</summary>
    public PolicyGateFrameSource(IFrameSource inner, ICapturePolicy? policy)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _policy = policy;
    }

    /// <inheritdoc />
    public async System.Collections.Generic.IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        await foreach (var frame in _inner.GetFramesAsync().ConfigureAwait(false))
        {
            if (!CapturePolicyGate.ShouldEmit(_policy, frame.Source))
            {
                RefusedFrameCount++;
                continue; // DROP before any downstream encode/emit
            }

            yield return frame;
        }
    }
}
