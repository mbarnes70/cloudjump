namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

/// <summary>
/// CJ-P2-10: PrivateModeCompositor must subtract OCCLUDER rects (higher-Z
/// windows overlapping the target) from the target rects — pixels inside an
/// occluder show the occluding window's content on screen, so they must be
/// blacked out even though they are inside a target rect.
/// </summary>
public class PrivateModeOcclusionTests
{
    private const int W = 8;
    private const int H = 8;

    /// <summary>Solid-red frame; Metadata.Bounds defaults to the full frame (identity screen mapping).</summary>
    private static FrameData MakeRedFrame(Rect? bounds = null)
    {
        var pixels = new byte[W * H * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0;       // B
            pixels[i + 1] = 0;   // G
            pixels[i + 2] = 255; // R
            pixels[i + 3] = 255; // A
        }
        return new FrameData
        {
            Pixels = pixels,
            Width = W,
            Height = H,
            Metadata = new FrameMetadata(1.0f, bounds ?? new Rect(0, 0, W, H))
        };
    }

    private static bool IsRed(FrameData f, int x, int y)
    {
        var i = (y * W + x) * 4;
        return f.Pixels[i] == 0 && f.Pixels[i + 1] == 0 && f.Pixels[i + 2] == 255 && f.Pixels[i + 3] == 255;
    }

    private static bool IsBlack(FrameData f, int x, int y)
    {
        var i = (y * W + x) * 4;
        return f.Pixels[i] == 0 && f.Pixels[i + 1] == 0 && f.Pixels[i + 2] == 0 && f.Pixels[i + 3] == 255;
    }

    [Fact]
    public void Occluder_InsideTarget_BlacksOnlyOccludedPixels()
    {
        var frame = MakeRedFrame();
        var targets = new[] { new Rect(0, 0, W, H) };
        var occluders = new[] { new Rect(2, 2, 4, 4) }; // covers x,y in [2,6)

        var result = PrivateModeCompositor.Composite(frame, targets, occluders);

        Assert.NotNull(result);
        Assert.True(IsRed(result!, 0, 0), "outside occluder stays visible");
        Assert.True(IsRed(result!, 7, 7), "outside occluder stays visible");
        Assert.True(IsBlack(result!, 2, 2), "inside occluder must be blacked");
        Assert.True(IsBlack(result!, 5, 5), "inside occluder must be blacked");
        Assert.True(IsRed(result!, 1, 2), "adjacent pixel outside occluder stays visible");
        Assert.True(IsRed(result!, 2, 6), "adjacent pixel outside occluder stays visible");
    }

    [Fact]
    public void Occluder_CoveringEntireTarget_BlacksWholeFrame()
    {
        var frame = MakeRedFrame();
        var targets = new[] { new Rect(0, 0, W, H) };
        var occluders = new[] { new Rect(0, 0, W, H) };

        var result = PrivateModeCompositor.Composite(frame, targets, occluders);

        Assert.NotNull(result);
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                Assert.True(IsBlack(result!, x, y), $"pixel ({x},{y}) must be blacked");
            }
        }
    }

    [Fact]
    public void NullOccluders_BackwardCompatible_WithTwoArgComposite()
    {
        var frame = MakeRedFrame();
        var targets = new[] { new Rect(1, 1, 4, 4) };

        var withNull = PrivateModeCompositor.Composite(frame, targets, null);
        var withEmpty = PrivateModeCompositor.Composite(frame, targets, Array.Empty<Rect>());
        var twoArg = PrivateModeCompositor.Composite(frame, targets);

        Assert.NotNull(withNull);
        Assert.NotNull(withEmpty);
        Assert.NotNull(twoArg);
        Assert.True(IsRed(withNull!, 2, 2));
        Assert.True(IsRed(withEmpty!, 2, 2));
        Assert.True(IsRed(twoArg!, 2, 2));
        Assert.Equal(twoArg!.Pixels, withNull!.Pixels);
        Assert.Equal(withNull.Pixels, withEmpty!.Pixels);
    }

    [Fact]
    public void Occluder_OutsideTarget_DoesNotChangeMasking()
    {
        var frame = MakeRedFrame();
        var targets = new[] { new Rect(0, 0, 4, 4) };
        var occluders = new[] { new Rect(10, 10, 5, 5) }; // fully outside the frame

        var result = PrivateModeCompositor.Composite(frame, targets, occluders);

        Assert.NotNull(result);
        Assert.True(IsRed(result!, 0, 0));
        Assert.True(IsBlack(result!, 7, 7)); // outside target stays black regardless
    }

    [Fact]
    public void Occluder_PartiallyOutsideTarget_ClampsAtFrameEdge()
    {
        var frame = MakeRedFrame();
        var targets = new[] { new Rect(0, 0, W, H) };
        var occluders = new[] { new Rect(6, 0, 10, H) }; // extends past the right edge

        var result = PrivateModeCompositor.Composite(frame, targets, occluders);

        Assert.NotNull(result);
        Assert.True(IsRed(result!, 5, 0), "left of occluder stays visible");
        Assert.True(IsBlack(result!, 6, 0), "inside occluder blacked");
        Assert.True(IsBlack(result!, 7, 7), "clamped to frame edge, no overrun");
    }

    [Fact]
    public void Occluder_WithScreenCoordinateBounds_MapsThroughMetadataBounds()
    {
        // Frame covers screen rect (100, 50, 8, 8); target and occluder are in
        // SCREEN coordinates and must be mapped like the two-arg composite maps
        // target rects.
        var frame = MakeRedFrame(new Rect(100, 50, W, H));
        var targets = new[] { new Rect(100, 50, W, H) };
        var occluders = new[] { new Rect(102, 52, 2, 2) }; // screen coords inside target

        var result = PrivateModeCompositor.Composite(frame, targets, occluders);

        Assert.NotNull(result);
        Assert.True(IsRed(result!, 0, 0), "outside occluder stays visible");
        Assert.True(IsBlack(result!, 2, 2), "occluder mapped through bounds");
        Assert.True(IsBlack(result!, 3, 3), "occluder mapped through bounds");
        Assert.True(IsRed(result!, 4, 4), "outside occluder stays visible");
    }
}