/// <summary>
/// Private-mode enforcement decorator (DESIGN.md §6.1 / §9, Phase 4): when private
/// mode is ENABLED, every frame is composited down to ONLY the target app's window
/// rects (via PrivateModeCompositor's rect API) before emission, so no other
/// program's content can ever reach the encode/emit step. When private mode is
/// DISABLED, frames pass through unchanged.
/// </summary>
/// <remarks>
/// FAIL CLOSED: while private mode is enabled, a frame whose target rects are
/// unknown (no rects stamped on its CaptureSourceContext and no rect provider, or
/// the provider yields null/empty) is DROPPED — never emitted unmasked. The
/// IPrivateModeCompositor seam stays fail-closed as well; this wiring uses the
/// rect API directly. Rects are resolved per frame: the source context's stamped
/// TargetRects win when non-empty, otherwise the caller-supplied provider delegate
/// is consulted (e.g. a window-handle → bounds lookup done at emit time).
/// Wrap this around any frame source, like PolicyGateFrameSource; compose policy
/// gate + private mode so refused frames are dropped before masking work.
/// </remarks>
namespace CloudJump.Capture;

using System;
using System.Collections.Generic;

/// <summary>
/// IFrameSource decorator that enforces private-mode masking on every frame while
/// private mode is enabled. Dropped frames (unknown target rects, or degenerate
/// frames the compositor refuses) are counted for diagnostics and never emitted.
/// </summary>
public sealed class PrivateModeFrameSource : IFrameSource
{
    private readonly IFrameSource _inner;
    private readonly Func<CaptureSourceContext?, IReadOnlyList<Rect>?>? _rectProvider;
    private volatile bool _privateModeEnabled;

    /// <summary>Number of frames dropped by private-mode enforcement (diagnostics only).</summary>
    public long DroppedFrameCount { get; private set; }

    /// <summary>
    /// Whether private-mode masking is currently active. Toggled by the caller
    /// (UI/session layer); off means frames pass through unmasked.
    /// </summary>
    public bool PrivateModeEnabled
    {
        get => _privateModeEnabled;
        set => _privateModeEnabled = value;
    }

    /// <summary>
    /// Wraps a frame source with private-mode enforcement.
    /// </summary>
    /// <param name="inner">The underlying frame source.</param>
    /// <param name="rectProvider">
    /// Optional resolver for target window rects (virtualized screen coordinates)
    /// for a frame's source; return null/empty when the rects are unknown. Only
    /// consulted when the frame's CaptureSourceContext.TargetRects is null/empty.
    /// </param>
    public PrivateModeFrameSource(
        IFrameSource inner,
        Func<CaptureSourceContext?, IReadOnlyList<Rect>?>? rectProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _rectProvider = rectProvider;
    }

    /// <inheritdoc />
    public async System.Collections.Generic.IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        await foreach (var frame in _inner.GetFramesAsync().ConfigureAwait(false))
        {
            if (!_privateModeEnabled)
            {
                yield return frame; // private mode off: pass through unmasked
                continue;
            }

            var rects = ResolveTargetRects(frame.Source);
            if (rects == null || rects.Count == 0)
            {
                DroppedFrameCount++;
                continue; // FAIL CLOSED: unknown target rects → drop, never emit full screen
            }

            // CJ-P2-10: subtract higher-Z windows overlapping the target rects —
            // what is visible there on screen is the occluding window's content.
            // Best-effort: unknown handle / enumeration failure → no occluders.
            var occluders = ResolveOccluders(frame.Source, rects);

            var masked = PrivateModeCompositor.Composite(frame, rects, occluders);
            if (masked == null)
            {
                DroppedFrameCount++;
                continue; // degenerate/malformed frame: nothing safe to emit
            }

            yield return masked;
        }
    }

    /// <summary>
    /// Resolves the target rects for a frame: rects stamped on the source context
    /// win when non-empty; otherwise the provider delegate is consulted.
    /// </summary>
    private IReadOnlyList<Rect>? ResolveTargetRects(CaptureSourceContext? source)
    {
        var stamped = source?.TargetRects;
        if (stamped != null && stamped.Count > 0)
        {
            return stamped;
        }

        return _rectProvider?.Invoke(source);
    }

    /// <summary>
    /// CJ-P2-10: resolves occluding (higher-Z) window rects for the target.
    /// Requires a real top-level window handle on the source context; without
    /// one (or when enumeration fails) no occlusion info is available and an
    /// empty list is returned — the target is then assumed unoccluded. Windows
    /// of the target's own process are excluded from occlusion (its dialogs are
    /// legitimate target content).
    /// </summary>
    private static IReadOnlyList<Rect> ResolveOccluders(CaptureSourceContext? source, IReadOnlyList<Rect> rects)
    {
        if (source == null || source.WindowHandle == 0)
        {
            return Array.Empty<Rect>();
        }

        List<Rect>? all = null;
        string? excludeProcess = string.IsNullOrEmpty(source.ProcessName) ? null : source.ProcessName;
        foreach (var rect in rects)
        {
            IReadOnlyList<Rect> occluders = WindowEnumerator.GetOccludingRects(source.WindowHandle, rect, excludeProcess);
            if (occluders.Count == 0)
            {
                continue;
            }
            all ??= new List<Rect>();
            all.AddRange(occluders);
        }
        return (IReadOnlyList<Rect>?)all ?? Array.Empty<Rect>();
    }
}