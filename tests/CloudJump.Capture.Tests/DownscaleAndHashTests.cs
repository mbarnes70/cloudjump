/// <summary>
/// Unit tests for downscale dimensions and hash stability.
/// </summary>
namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

public sealed class DownscaleAndHashTests
{
    [Theory]
    [InlineData(1920, 1080, 1920, 1920, 1080)] // Already ≤1920, no change
    [InlineData(3840, 2160, 1920, 1920, 1080)] // 4K → 1920 wide
    [InlineData(2560, 1440, 1920, 1920, 1080)] // 1440p → 1920 wide
    [InlineData(1280, 720, 1920, 1280, 720)]   // 720p → no change
    [InlineData(5120, 2880, 1920, 1920, 1080)] // 5K → 1920 wide
    [InlineData(1921, 1080, 1920, 1920, 1079)] // Just over 1920
    public void DownscaleDimensions_ProducesExpectedResults(
        int inputWidth, int inputHeight, int maxWidth,
        int expectedWidth, int expectedHeight)
    {
        // Act
        var (actualWidth, actualHeight) = CaptureService.DownscaleDimensions(
            inputWidth, inputHeight, maxWidth);

        // Assert
        Assert.Equal(expectedWidth, actualWidth);
        Assert.Equal(expectedHeight, actualHeight);
    }

    [Fact]
    public void DownscaleDimensions_PreservesAspectRatio()
    {
        // Arrange
        var testCases = new[]
        {
            (3840, 2160), // 16:9
            (2560, 1600), // 16:10
            (3440, 1440), // 21:9 ultrawide
            (2048, 1536), // 4:3
        };

        foreach (var (w, h) in testCases)
        {
            // Act
            var (dw, dh) = CaptureService.DownscaleDimensions(w, h, 1920);

            // Assert: aspect ratio preserved (within integer rounding)
            double originalRatio = (double)w / h;
            double downscaledRatio = (double)dw / dh;
            Assert.Equal(originalRatio, downscaledRatio, 2); // 2 decimal places
            Assert.True(dw <= 1920);
        }
    }

    [Fact]
    public void AverageHash_IdenticalPixels_ProducesSameHash()
    {
        // Arrange
        var pixels1 = CreateCheckerboardPattern(100, 100);
        var pixels2 = CreateCheckerboardPattern(100, 100); // Identical

        // Act
        var hash1 = AverageHash.Compute(pixels1, 100, 100);
        var hash2 = AverageHash.Compute(pixels2, 100, 100);

        // Assert
        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void AverageHash_DifferentPixels_ProducesDifferentHash()
    {
        // Arrange: structurally different patterns (inverted bright/dark cells).
        // NOTE: hue-only changes with the same structure do NOT change an aHash
        // (it is mean-relative), so the differing pair must differ in layout.
        var pixels1 = CreateCheckerboardPattern(100, 100, 255, 0, 0);          // Red/black
        var pixels2 = FakeFrameSource.CreateCheckerboardPixels(100, 100, 0, 0, 0, 255, 0, 0); // Inverted

        // Act
        var hash1 = AverageHash.Compute(pixels1, 100, 100);
        var hash2 = AverageHash.Compute(pixels2, 100, 100);

        // Assert
        Assert.NotEqual(hash1, hash2);
        // Should have significant Hamming distance
        var distance = AverageHash.HammingDistance(hash1, hash2);
        Assert.True(distance > 10, $"Expected significant difference, got {distance}");
    }

    [Fact]
    public void AverageHash_HammingDistance_ZeroForIdentical()
    {
        // Arrange
        var pixels = CreateCheckerboardPattern(100, 100);
        var hash = AverageHash.Compute(pixels, 100, 100);

        // Act
        var distance = AverageHash.HammingDistance(hash, hash);

        // Assert
        Assert.Equal(0, distance);
    }

    [Fact]
    public void AverageHash_HammingDistance_Symmetric()
    {
        // Arrange
        var pixels1 = CreateCheckerboardPattern(100, 100, 255, 0, 0);
        var pixels2 = CreateCheckerboardPattern(100, 100, 0, 255, 0);
        var hash1 = AverageHash.Compute(pixels1, 100, 100);
        var hash2 = AverageHash.Compute(pixels2, 100, 100);

        // Act
        var d1 = AverageHash.HammingDistance(hash1, hash2);
        var d2 = AverageHash.HammingDistance(hash2, hash1);

        // Assert
        Assert.Equal(d1, d2);
    }

    [Fact]
    public void AverageHash_EmptyPixels_ReturnsZero()
    {
        // Act
        var hash = AverageHash.Compute(Array.Empty<byte>(), 100, 100);

        // Assert
        Assert.Equal(0UL, hash);
    }

    [Fact]
    public void AverageHash_NullPixels_ReturnsZero()
    {
        // Act
        var hash = AverageHash.Compute(null!, 100, 100);

        // Assert
        Assert.Equal(0UL, hash);
    }

    [Fact]
    public void AverageHash_VariedPixels_NonZeroHash()
    {
        // Arrange: checkerboard pattern should produce non-zero hash
        var pixels = CreateCheckerboardPattern(100, 100, 255, 0, 0);

        // Act
        var hash = AverageHash.Compute(pixels, 100, 100);

        // Assert: Non-zero hash (some bits should be set)
        Assert.NotEqual(0UL, hash);
    }

    private static byte[] CreateCheckerboardPattern(int width, int height, byte r = 255, byte g = 0, byte b = 0)
    {
        return FakeFrameSource.CreateCheckerboardPixels(width, height, r, g, b, 50);
    }
}