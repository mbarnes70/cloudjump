/// <summary>
/// CJ-P2-9: enforcement of the capture exclusion policy on WHOLE-DESKTOP frames.
/// Full-desktop capture carries no single-process identity (every frame is
/// Kind=Desktop), so frame-level policy refusal can never fire for a visible
/// terminal or excluded app — the window is simply part of the desktop. The
/// fix: before encoding, mask (fill opaque black) the screen rects of every
/// top-level window whose frame the policy / hard refusals would refuse, so
/// refused content never reaches the encoder or the model.
/// </summary>
namespace CloudJump.Capture;

using System;
using System.Collections.Generic;
using System.Drawing;

public static class RefusedWindowMasker
{
    /// <summary>
    /// Maps a screen-coordinate rect (virtualized desktop coords) into pixel
    /// coordinates of a bitmap that covers the screen region starting at
    /// (<paramref name="originScreenX"/>, <paramref name="originScreenY"/>) and
    /// scaled by <paramref name="scaleX"/>/<paramref name="scaleY"/> (e.g. a
    /// downscale factor). Pure geometry — unit-testable without a screen.
    /// </summary>
    public static Rect MapScreenRectToPixelRect(
        Rect screenRect,
        int originScreenX,
        int originScreenY,
        float scaleX,
        float scaleY)
    {
        float x0 = (screenRect.X - originScreenX) * scaleX;
        float y0 = (screenRect.Y - originScreenY) * scaleY;
        float x1 = (screenRect.X + screenRect.Width - originScreenX) * scaleX;
        float y1 = (screenRect.Y + screenRect.Height - originScreenY) * scaleY;

        // Floor/ceil so a rect that only PARTIALLY covers the frame still masks
        // its visible edge pixels (never under-mask).
        int px0 = (int)MathF.Floor(x0);
        int py0 = (int)MathF.Floor(y0);
        int px1 = (int)MathF.Ceiling(x1);
        int py1 = (int)MathF.Ceiling(y1);

        return new Rect(px0, py0, px1 - px0, py1 - py0);
    }

    /// <summary>
    /// Determines whether a top-level window's pixels must be masked on a
    /// whole-desktop frame: true when the capture policy gate would refuse a
    /// per-window frame from that window's process (hard refusals ALWAYS apply,
    /// independent of user policy configuration).
    /// </summary>
    public static bool IsRefused(TopLevelWindowInfo window, ICapturePolicy? policy)
    {
        var source = new CaptureSourceContext
        {
            Kind = CaptureSourceKind.Window,
            ProcessName = window.ProcessName,
            ProcessId = window.ProcessId,
            WindowTitle = window.Title,
            WindowHandle = window.Handle
        };
        return !CapturePolicyGate.ShouldEmit(policy, source);
    }

    /// <summary>
    /// Blacks out every top-level window that the policy gate would refuse
    /// (CJ-P2-9), IN PLACE on <paramref name="bmp"/>. Returns the number of
    /// windows masked. Best-effort and bounded: enumeration failures mask
    /// nothing and never throw, so a broken enumeration degrades to the old
    /// behavior instead of breaking capture.
    /// </summary>
    /// <param name="bmp">Target bitmap (already at capture resolution / downscale).</param>
    /// <param name="policy">Capture policy (null = hard refusals only).</param>
    /// <param name="originScreenX">Screen X of the bitmap's top-left corner.</param>
    /// <param name="originScreenY">Screen Y of the bitmap's top-left corner.</param>
    /// <param name="scaleX">Screen units per pixel along X (e.g. downW / screenW).</param>
    /// <param name="scaleY">Screen units per pixel along Y.</param>
    public static int MaskRefusedWindows(
        Bitmap bmp,
        ICapturePolicy? policy,
        int originScreenX,
        int originScreenY,
        float scaleX,
        float scaleY)
    {
        ArgumentNullException.ThrowIfNull(bmp);
        return MaskRefusedWindows(
            WindowEnumerator.EnumerateTopLevelWindows(),
            bmp,
            policy,
            originScreenX,
            originScreenY,
            scaleX,
            scaleY);
    }

    /// <summary>
    /// Injectable-window overload of <see cref="MaskRefusedWindows(Bitmap, ICapturePolicy?, int, int, float, float)"/>
    /// — masks the given window list instead of enumerating the live desktop.
    /// Exists so the masking geometry + decision logic are unit-testable
    /// without depending on which windows happen to be open.
    /// </summary>
    public static int MaskRefusedWindows(
        IReadOnlyList<TopLevelWindowInfo> windows,
        Bitmap bmp,
        ICapturePolicy? policy,
        int originScreenX,
        int originScreenY,
        float scaleX,
        float scaleY)
    {
        ArgumentNullException.ThrowIfNull(bmp);
        ArgumentNullException.ThrowIfNull(windows);
        if (scaleX <= 0f || scaleY <= 0f)
        {
            return 0; // degenerate mapping — nothing sensible to mask
        }

        int masked = 0;
        try
        {
            if (windows.Count == 0)
            {
                return 0;
            }

            using var g = Graphics.FromImage(bmp);
            using var brush = new SolidBrush(Color.Black);
            foreach (var window in windows)
            {
                if (!IsRefused(window, policy))
                {
                    continue;
                }

                var pixelRect = MapScreenRectToPixelRect(
                    window.Bounds, originScreenX, originScreenY, scaleX, scaleY);
                if (pixelRect.IsEmpty)
                {
                    continue; // degenerate mapping: nothing to mask
                }

                // Clip to the bitmap: rects entirely off the bitmap are not masked
                // (and not counted); partially visible ones mask their on-screen portion.
                var ix0 = Math.Max(0, (int)pixelRect.X);
                var iy0 = Math.Max(0, (int)pixelRect.Y);
                var ix1 = Math.Min(bmp.Width, (int)(pixelRect.X + pixelRect.Width));
                var iy1 = Math.Min(bmp.Height, (int)(pixelRect.Y + pixelRect.Height));
                if (ix1 <= ix0 || iy1 <= iy0)
                {
                    continue;
                }

                g.FillRectangle(brush, ix0, iy0, ix1 - ix0, iy1 - iy0);
                masked++;
            }
        }
        catch (Exception)
        {
            // Best-effort: never let masking failures break capture itself.
        }
        return masked;
    }
}