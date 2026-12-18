/// <summary>
/// Per-monitor DPI scale factor and bounds, attached to each captured frame
/// so that screen coordinates map correctly when the frame is later
/// downsampled or displayed on a different monitor.
/// </summary>
namespace CloudJump.Capture;

using System.Numerics;

public struct FrameMetadata
{
    /// <summary>Per-monitor DPI scale factor (e.g. 1.0, 1.25, 1.5, 2.0).</summary>
    public float ScaleFactor { get; init; }

    /// <summary>Monitor rectangle in virtualized screen coordinates (left, top, right, bottom).</summary>
    public Rect Bounds { get; init; }

    /// <summary>Constructs a FrameMetadata instance.</summary>
    /// <param name="scaleFactor">Per-monitor DPI scale factor.</param>
    /// <param name="bounds">Monitor rectangle in virtualized screen coordinates.</param>
    public FrameMetadata(float scaleFactor, Rect bounds)
    {
        ScaleFactor = scaleFactor;
        Bounds = bounds;
    }
}