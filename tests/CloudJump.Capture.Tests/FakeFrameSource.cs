/// <summary>
/// Fake frame source for testing - produces synthetic frames (solid colors, noise)
/// without requiring a real screen capture.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CloudJump.Capture;

/// <summary>
/// A fake frame source that produces a predetermined sequence of frames for testing.
/// </summary>
public sealed class FakeFrameSource : IFrameSource
{
    private readonly List<FrameData> _frames;
    private readonly TimeSpan _delayBetweenFrames;

    /// <summary>
    /// Creates a fake frame source with the given frames.
    /// </summary>
    /// <param name="frames">The frames to emit in sequence.</param>
    /// <param name="delayBetweenFrames">Optional delay between frames (default: 10ms).</param>
    public FakeFrameSource(IEnumerable<FrameData> frames, TimeSpan? delayBetweenFrames = null)
    {
        _frames = new List<FrameData>(frames);
        _delayBetweenFrames = delayBetweenFrames ?? TimeSpan.FromMilliseconds(10);
    }

    /// <summary>
    /// Creates a fake frame source that emits a single solid-color frame repeatedly.
    /// </summary>
    public static FakeFrameSource CreateSolidColor(int width, int height, byte r, byte g, byte b, int frameCount = 10)
    {
        var frames = new List<FrameData>();
        var pixels = CreateSolidColorPixels(width, height, r, g, b);
        var jpegBytes = CreateFakeJpeg(width, height);

        for (int i = 0; i < frameCount; i++)
        {
            frames.Add(new FrameData
            {
                Pixels = pixels,
                JpegBytes = jpegBytes,
                Metadata = new FrameMetadata(1.0f, new Rect(0, 0, width, height)),
                Timestamp = DateTime.UtcNow.AddMilliseconds(i * 100),
                Width = width,
                Height = height
            });
        }

        return new FakeFrameSource(frames);
    }

    /// <summary>
    /// Creates a fake frame source that alternates between two distinct patterns (simulating change).
    /// </summary>
    public static FakeFrameSource CreateAlternatingPatterns(int width, int height, int frameCount = 10)
    {
        var frames = new List<FrameData>();
        // NOTE: two patterns must be structurally different (inverted cell parity), not just a
        // different hue at the same structure — aHash is mean-relative, so hue changes that keep
        // the bright/dark layout produce identical hashes (red vs green checkerboard collide).
        var pixels1 = CreateCheckerboardPixels(width, height, 255, 0, 0, 0, 0, 0); // Red/black
        var pixels2 = CreateCheckerboardPixels(width, height, 0, 0, 0, 255, 0, 0); // Inverted
        var jpegBytes1 = CreateFakeJpeg(width, height);
        var jpegBytes2 = CreateFakeJpeg(width, height);

        for (int i = 0; i < frameCount; i++)
        {
            bool useFirst = i % 2 == 0;
            frames.Add(new FrameData
            {
                Pixels = useFirst ? pixels1 : pixels2,
                JpegBytes = useFirst ? jpegBytes1 : jpegBytes2,
                Metadata = new FrameMetadata(1.0f, new Rect(0, 0, width, height)),
                Timestamp = DateTime.UtcNow.AddMilliseconds(i * 100),
                Width = width,
                Height = height
            });
        }

        return new FakeFrameSource(frames);
    }

    /// <summary>
    /// Creates a fake frame source with a changed frame after N identical frames.
    /// </summary>
    public static FakeFrameSource CreateWithChangeAfter(int width, int height, int identicalFrames, int totalFrames)
    {
        var frames = new List<FrameData>();
        var pixels1 = CreateCheckerboardPixels(width, height, 100, 100, 100, 50); // Gray checkerboard
        var pixels2 = CreateCheckerboardPixels(width, height, 200, 200, 200, 50); // Light gray checkerboard
        var jpegBytes = CreateFakeJpeg(width, height);

        for (int i = 0; i < totalFrames; i++)
        {
            frames.Add(new FrameData
            {
                Pixels = i < identicalFrames ? pixels1 : pixels2,
                JpegBytes = jpegBytes,
                Metadata = new FrameMetadata(1.0f, new Rect(0, 0, width, height)),
                Timestamp = DateTime.UtcNow.AddMilliseconds(i * 100),
                Width = width,
                Height = height
            });
        }

        return new FakeFrameSource(frames);
    }

    /// <summary>
    /// Creates a fake frame source that advances a fake time provider between frames.
    /// </summary>
    public static FakeFrameSource CreateWithTimeProvider(
        int width, int height,
        FakeTimeProvider timeProvider,
        Func<FakeTimeProvider, FrameData> frameFactory,
        int frameCount,
        TimeSpan? advancePerFrame = null)
    {
        var frames = new List<FrameData>();
        var advance = advancePerFrame ?? TimeSpan.FromSeconds(1);

        for (int i = 0; i < frameCount; i++)
        {
            frames.Add(frameFactory(timeProvider));
            timeProvider.Advance(advance);
        }

        return new FakeFrameSource(frames);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<FrameData> GetFramesAsync()
    {
        foreach (var frame in _frames)
        {
            yield return frame;
            await Task.Delay(_delayBetweenFrames);
        }
    }

    public static byte[] CreateSolidColorPixels(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            // BGRA format
            pixels[i * 4] = b;     // Blue
            pixels[i * 4 + 1] = g; // Green
            pixels[i * 4 + 2] = r; // Red
            pixels[i * 4 + 3] = 255; // Alpha
        }
        return pixels;
    }

    public static byte[] CreateCheckerboardPixels(int width, int height, byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
    {
        var pixels = new byte[width * height * 4];
        int squareSize = Math.Max(1, Math.Min(width, height) / 16); // ~8x8 grid
        
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int squareX = x / squareSize;
                int squareY = y / squareSize;
                bool useFirst = (squareX + squareY) % 2 == 0;
                
                byte r = useFirst ? r1 : r2;
                byte g = useFirst ? g1 : g2;
                byte b = useFirst ? b1 : b2;
                
                int idx = (y * width + x) * 4;
                pixels[idx] = b;
                pixels[idx + 1] = g;
                pixels[idx + 2] = r;
                pixels[idx + 3] = 255;
            }
        }
        return pixels;
    }

    public static byte[] CreateCheckerboardPixels(int width, int height, byte r, byte g, byte b, byte altValue)
    {
        // Creates a checkerboard with the given color and a darker/lighter variant
        byte r2 = (byte)Math.Clamp(r - altValue, 0, 255);
        byte g2 = (byte)Math.Clamp(g - altValue, 0, 255);
        byte b2 = (byte)Math.Clamp(b - altValue, 0, 255);
        return CreateCheckerboardPixels(width, height, r, g, b, r2, g2, b2);
    }

    public static byte[] CreateFakeJpeg(int width, int height)
    {
        // Minimal valid JPEG header for testing (not a real image)
        return new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
    }
}