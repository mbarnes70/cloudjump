/// <summary>
/// Regression tests for the P1-2 AverageHash defect: the bit-set loop used
/// `1u << (63 - i)` — a 32-bit int shift whose counts >= 32 wrap (masked to
/// 5 bits), aliasing the upper-half cells onto the lower 32 bits so the top
/// 32 bits of every hash were always zero. These tests pin that the full
/// 64-bit range is actually used.
/// </summary>
namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

public sealed class AverageHashRangeTests
{
    [Fact]
    public void AverageHash_BrightTopHalf_SetsUpper32HashBits()
    {
        // Bright top half / dark bottom half: cells 0..31 (top rows of the 8x8
        // downsample) exceed the mean, so with correct 64-bit shifts hash bits
        // 63..32 are set. With the old `1u` bug those shifted bits aliased into
        // positions 31..0 and hash >> 32 was always 0.
        var pixels = CreateHalfSplitPixels(64, 64, brightTop: true);

        var hash = AverageHash.Compute(pixels, 64, 64);

        Assert.NotEqual(0UL, hash);
        Assert.NotEqual(0UL, hash >> 32); // upper 32 bits actually used
    }

    [Fact]
    public void AverageHash_DifferingOnlyInUpperHalf_ProducesDifferentHashes()
    {
        // Same images with the bright half swapped top<->bottom. Under the old
        // bug both hashed to the same value (all bright-half bits aliased onto
        // the same lower-32 positions); with the fix they must differ.
        var topBright = AverageHash.Compute(CreateHalfSplitPixels(64, 64, brightTop: true), 64, 64);
        var bottomBright = AverageHash.Compute(CreateHalfSplitPixels(64, 64, brightTop: false), 64, 64);

        Assert.NotEqual(topBright, bottomBright);
    }

    private static byte[] CreateHalfSplitPixels(int width, int height, bool brightTop)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            bool bright = brightTop ? y < height / 2 : y >= height / 2;
            byte v = bright ? (byte)255 : (byte)0;
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                pixels[idx] = v;         // B
                pixels[idx + 1] = v;     // G
                pixels[idx + 2] = v;     // R
                pixels[idx + 3] = 255;   // A
            }
        }
        return pixels;
    }
}