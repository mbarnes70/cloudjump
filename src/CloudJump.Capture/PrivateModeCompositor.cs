/// <summary>
/// Private-mode compositor (DESIGN.md §6.1 / §9, Phase 4): reduces a captured
/// frame to ONLY the target app's windows, composited on black, so no other
/// program's content can ever enter an encoded/emitted frame.
/// </summary>
/// <remarks>
/// Pure image math on the BGRA32 frame buffer — no Win32 window enumeration in
/// the compositor itself. CaptureSourceContext carries only a WindowHandle
/// (no bounds), so callers supply the target window rects explicitly via the
/// rect-based API. CJ-P2-10: the rect API also accepts OCCLUDER rects —
/// windows ABOVE the target in Z-order whose pixels cover part of the target
/// rect; those pixels are blacked out too, because what is visible on screen
/// there is the occluding window's content, not the target's (resolve them via
/// WindowEnumerator.GetOccludingRects). The IPrivateModeCompositor seam method
/// fails closed (returns null → frame is dropped) because with no rect source
/// it cannot prove a frame is clean; it never falls back to the full screen.
/// Wiring into CapturePolicyGate / CaptureService is deferred to the
/// orchestrator (no call site exists yet).
/// </remarks>
namespace CloudJump.Capture;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

public sealed class PrivateModeCompositor : IPrivateModeCompositor
{
    /// <summary>
    /// Seam entry point. CaptureSourceContext provides no window bounds, so we
    /// cannot determine which pixels belong to the target app — fail closed and
    /// drop the frame (null) rather than risk emitting other programs' content.
    /// </summary>
    public Task<FrameData?> CompositeAsync(FrameData frame, CaptureSourceContext source)
    {
        return Task.FromResult<FrameData?>(null);
    }

    /// <summary>
    /// Composites the frame down to only the given target window rects on black.
    /// Rects are in virtualized screen coordinates and are mapped into frame
    /// pixel coordinates via the frame's Metadata.Bounds when those are set.
    /// Every pixel outside all target rects is set to opaque black; pixels
    /// inside the rects are left untouched. If no target rect intersects the
    /// frame (window minimized/closed/off-screen), the whole frame is black —
    /// never the untouched full screen.
    /// </summary>
    /// <param name="frame">The captured frame to mask.</param>
    /// <param name="targetRects">The target app's window rects (screen coordinates).</param>
    /// <param name="occluderRects">
    /// CJ-P2-10: rects of OTHER windows that sit ABOVE the target window in
    /// Z-order and overlap the target rects (screen coordinates, same mapping
    /// as the target rects). Pixels inside these rects belong to the occluding
    /// window on screen, so they are blacked out even though they are inside a
    /// target rect. Null/empty = no occlusion known (target assumed topmost).
    /// </param>
    /// <returns>The masked frame, or null for degenerate (zero-size/empty) input.</returns>
    public static FrameData? Composite(FrameData frame, IReadOnlyList<Rect> targetRects, IReadOnlyList<Rect>? occluderRects = null)
    {
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            return null; // zero-size frame: nothing to composite, nothing to emit
        }

        var bytes = frame.Width * frame.Height * 4;
        if (frame.Pixels.Length < bytes)
        {
            return null; // malformed buffer — fail closed
        }

        var output = (byte[])frame.Pixels.Clone();

        // Map screen-coordinate rects into frame pixel coordinates. Metadata.Bounds
        // describes the region the frame covers; when empty, rects are already in
        // frame pixel coordinates.
        var bounds = frame.Metadata.Bounds;
        float sx = 1f, sy = 1f, ox = 0f, oy = 0f;
        if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
        {
            sx = frame.Width / bounds.Width;
            sy = frame.Height / bounds.Height;
            ox = -bounds.X * sx;
            oy = -bounds.Y * sy;
        }

        // Per-row coverage: for each row, zero the pixels not covered by any target
        // rect intersecting that row, then subtract the occluder rects (CJ-P2-10:
        // pixels of higher-Z windows overlapping the target are NOT the target's).
        var covered = new bool[frame.Width];
        for (var y = 0; y < frame.Height; y++)
        {
            Array.Clear(covered);
            foreach (var rect in targetRects)
            {
                if (rect.IsEmpty)
                {
                    continue;
                }

                var x0 = (int)MathF.Floor(rect.X * sx + ox);
                var y0 = (int)MathF.Floor(rect.Y * sy + oy);
                var x1 = (int)MathF.Ceiling((rect.X + rect.Width) * sx + ox);
                var y1 = (int)MathF.Ceiling((rect.Y + rect.Height) * sy + oy);

                // Clamp to frame bounds (intersection with the frame).
                if (y < y0 || y >= y1)
                {
                    continue;
                }

                var cx0 = Math.Clamp(x0, 0, frame.Width);
                var cx1 = Math.Clamp(x1, 0, frame.Width);
                for (var x = cx0; x < cx1; x++)
                {
                    covered[x] = true;
                }
            }

            // CJ-P2-10: black out pixels covered by occluding (higher-Z) windows.
            if (occluderRects != null)
            {
                foreach (var occ in occluderRects)
                {
                    if (occ.IsEmpty)
                    {
                        continue;
                    }

                    var ox0 = (int)MathF.Floor(occ.X * sx + ox);
                    var oy0 = (int)MathF.Floor(occ.Y * sy + oy);
                    var ox1 = (int)MathF.Ceiling((occ.X + occ.Width) * sx + ox);
                    var oy1 = (int)MathF.Ceiling((occ.Y + occ.Height) * sy + oy);

                    if (y < oy0 || y >= oy1)
                    {
                        continue;
                    }

                    var cox0 = Math.Clamp(ox0, 0, frame.Width);
                    var cox1 = Math.Clamp(ox1, 0, frame.Width);
                    for (var x = cox0; x < cox1; x++)
                    {
                        covered[x] = false;
                    }
                }
            }

            var rowStart = y * frame.Width * 4;
            for (var x = 0; x < frame.Width; x++)
            {
                if (!covered[x])
                {
                    var i = rowStart + (x * 4);
                    output[i] = 0;
                    output[i + 1] = 0;
                    output[i + 2] = 0;
                    output[i + 3] = 255; // opaque black
                }
            }
        }

        return new FrameData
        {
            Pixels = output,
            JpegBytes = Array.Empty<byte>(), // re-encoded downstream; never reuse the pre-mask JPEG
            Metadata = frame.Metadata,
            Timestamp = frame.Timestamp,
            Sequence = frame.Sequence,
            Width = frame.Width,
            Height = frame.Height,
            Source = frame.Source
        };
    }
}
