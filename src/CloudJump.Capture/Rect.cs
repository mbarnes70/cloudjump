/// <summary>
/// Simple rectangle struct for monitor bounds and layout geometry.
/// </summary>
namespace CloudJump.Capture;

public struct Rect
{
    /// <summary>X coordinate of the left edge.</summary>
    public float X;

    /// <summary>Y coordinate of the top edge.</summary>
    public float Y;

    /// <summary>Width of the rectangle.</summary>
    public float Width;

    /// <summary>Height of the rectangle.</summary>
    public float Height;

    /// <summary>Constructs a Rect instance.</summary>
    /// <param name="x">Left coordinate.</param>
    /// <param name="y">Top coordinate.</param>
    /// <param name="width">Rectangle width.</param>
    /// <param name="height">Rectangle height.</param>
    public Rect(float x, float y, float width, float height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    /// <summary>Empty rectangle.</summary>
    public static Rect Empty => new Rect(0, 0, 0, 0);

    /// <summary>Whether the rectangle has non-zero area.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;
}