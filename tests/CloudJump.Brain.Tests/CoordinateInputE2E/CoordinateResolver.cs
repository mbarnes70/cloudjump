using Interop.UIAutomationClient;

namespace CloudJump.Brain.Tests.CoordinateInputE2E;

/// <summary>
/// Pass-through resolver from UIA bounding rectangles to physical screen
/// pixels for the coordinate-input E2E tier. The committed Phase-2 sink
/// (RealInputSink) normalizes absolute screen pixels to the 0..65535 range
/// SendInput requires before it calls the native API, so this layer
/// deliberately performs no scaling of its own: UIA reports bounding
/// rectangles in physical pixels and they are handed to the sink verbatim.
/// </summary>
internal static class CoordinateResolver
{
    /// <summary>Center of a UIA element's bounding rectangle, in physical screen pixels.</summary>
    public static (int X, int Y) CenterOf(IUIAutomationElement element)
    {
        tagRECT r = element.CurrentBoundingRectangle;
        return ((int)((r.left + r.right) / 2), (int)((r.top + r.bottom) / 2));
    }

    /// <summary>A point offset from the element's center by the given pixel deltas.</summary>
    public static (int X, int Y) Offset(IUIAutomationElement element, int dx, int dy)
    {
        (int x, int y) = CenterOf(element);
        return (x + dx, y + dy);
    }
}
