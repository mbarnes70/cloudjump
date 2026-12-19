/// <summary>
/// Tests for the private-mode compositor: only the target app's window rects
/// survive; everything else is opaque black. Synthetic frames only — no real
/// screen capture. Fail-closed rules: missing/zero target rects → all black,
/// degenerate frames → dropped (null), never the untouched full screen.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Collections.Generic;
using CloudJump.Capture;
using Xunit;

public sealed class PrivateModeCompositorTests
{
    /// <summary>Makes a synthetic BGRA32 frame with opaque color (r,g,b) everywhere.</summary>
    private static FrameData Frame(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;      // BGRA32: blue
            pixels[i + 1] = g;  // green
            pixels[i + 2] = r;  // red
            pixels[i + 3] = 255;
        }

        return new FrameData
        {
            Pixels = pixels,
            JpegBytes = new byte[] { 1, 2, 3 },
            Metadata = new FrameMetadata(1.0f, new Rect(0, 0, width, height)),
            Timestamp = DateTime.UtcNow,
            Width = width,
            Height = height
        };
    }

    private static IReadOnlyList<Rect> Rects(params Rect[] rects) => rects;

    private static bool IsBlack(byte[] px, int index)
    {
        return px[index] == 0 && px[index + 1] == 0 && px[index + 2] == 0 && px[index + 3] == 255;
    }

    private static bool IsColor(byte[] px, int index, byte r, byte g, byte b)
    {
        return px[index] == b && px[index + 1] == g && px[index + 2] == r && px[index + 3] == 255;
    }

    [Fact]
    public void PixelsOutsideTargetRect_AreBlack()
    {
        var frame = Frame(8, 8, 200, 100, 50);
        var result = PrivateModeCompositor.Composite(frame, Rects(new Rect(2, 2, 4, 4)));

        Assert.NotNull(result);
        var px = result!.Pixels;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var idx = (y * 8 + x) * 4;
                var inside = x >= 2 && x < 6 && y >= 2 && y < 6;
                if (inside)
                {
                    Assert.True(IsColor(px, idx, 200, 100, 50), $"({x},{y}) should be untouched");
                }
                else
                {
                    Assert.True(IsBlack(px, idx), $"({x},{y}) should be black");
                }
            }
        }
    }

    [Fact]
    public void InsideTargetRect_IsUntouched()
    {
        var frame = Frame(4, 4, 10, 20, 30);
        var result = PrivateModeCompositor.Composite(frame, Rects(new Rect(0, 0, 4, 4)));

        Assert.NotNull(result);
        for (var i = 0; i < result!.Pixels.Length; i += 4)
        {
            Assert.True(IsColor(result.Pixels, i, 10, 20, 30));
        }
    }

    [Fact]
    public void TargetMissing_AllPixelsBlack_FailClosed()
    {
        var frame = Frame(4, 4, 255, 255, 255);

        // No rects at all (minimized/closed window) → all black, never full screen.
        var result = PrivateModeCompositor.Composite(frame, Rects());
        Assert.NotNull(result);
        for (var i = 0; i < result!.Pixels.Length; i += 4)
        {
            Assert.True(IsBlack(result.Pixels, i));
        }

        // Rect fully off-frame → same fail-closed result.
        var off = PrivateModeCompositor.Composite(frame, Rects(new Rect(100, 100, 10, 10)));
        Assert.NotNull(off);
        for (var i = 0; i < off!.Pixels.Length; i += 4)
        {
            Assert.True(IsBlack(off.Pixels, i));
        }
    }

    [Fact]
    public void MultipleTargetRects_AllPreserved()
    {
        var frame = Frame(10, 10, 7, 8, 9);
        var result = PrivateModeCompositor.Composite(
            frame,
            Rects(new Rect(0, 0, 3, 3), new Rect(6, 0, 4, 3), new Rect(3, 6, 4, 4)));

        Assert.NotNull(result);
        var px = result!.Pixels;
        for (var y = 0; y < 10; y++)
        {
            for (var x = 0; x < 10; x++)
            {
                var idx = (y * 10 + x) * 4;
                var inside = (x < 3 && y < 3) || (x >= 6 && y < 3) || (x >= 3 && x < 7 && y >= 6);
                if (inside)
                {
                    Assert.True(IsColor(px, idx, 7, 8, 9), $"({x},{y}) should be untouched");
                }
                else
                {
                    Assert.True(IsBlack(px, idx), $"({x},{y}) should be black");
                }
            }
        }
    }

    [Fact]
    public void ZeroSizeFrame_ReturnsNull_NoCrash()
    {
        var zero = new FrameData
        {
            Pixels = Array.Empty<byte>(),
            Width = 0,
            Height = 0,
            Metadata = new FrameMetadata(1.0f, Rect.Empty)
        };

        Assert.Null(PrivateModeCompositor.Composite(zero, Rects(new Rect(0, 0, 1, 1))));
        Assert.Null(PrivateModeCompositor.Composite(zero, Rects()));

        // Negative dimensions: same fail-closed behavior.
                var negative = new FrameData
                {
                    Pixels = zero.Pixels,
                    Width = -1,
                    Height = 5,
                    Metadata = zero.Metadata,
                    Timestamp = zero.Timestamp,
                    JpegBytes = zero.JpegBytes,
                    Source = zero.Source
                };
                Assert.Null(PrivateModeCompositor.Composite(negative, Rects(new Rect(0, 0, 1, 1))));
            }

    [Fact]
    public void MalformedPixelBuffer_ReturnsNull_FailClosed()
    {
        var frame = Frame(4, 4, 1, 2, 3);
                frame = new FrameData
                {
                    Pixels = new byte[10],
                    JpegBytes = frame.JpegBytes,
                    Metadata = frame.Metadata,
                    Timestamp = frame.Timestamp,
                    Width = frame.Width,
                    Height = frame.Height,
                    Source = frame.Source
                }; // too short for 4x4 BGRA

        Assert.Null(PrivateModeCompositor.Composite(frame, Rects(new Rect(0, 0, 4, 4))));
    }

    [Fact]
    public void PartiallyClippedRect_ClampsToFrameBounds()
    {
        var frame = Frame(4, 4, 5, 6, 7);
        // Rect extends past the right/bottom edges.
        var result = PrivateModeCompositor.Composite(frame, Rects(new Rect(2, 2, 10, 10)));

        Assert.NotNull(result);
        var px = result!.Pixels;
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                var idx = (y * 4 + x) * 4;
                var inside = x >= 2 && y >= 2;
                if (inside)
                {
                    Assert.True(IsColor(px, idx, 5, 6, 7));
                }
                else
                {
                    Assert.True(IsBlack(px, idx));
                }
            }
        }
    }

    [Fact]
    public void SourceMapping_RectsInScreenCoords_AreMappedViaMetadataBounds()
    {
        // Frame covers screen region (100,50)-(104,54); rect (101,51,2,2) in screen
        // coords maps to pixels x in [1,3), y in [1,3).
        var frame = Frame(4, 4, 42, 43, 44);
                frame = new FrameData
                {
                    Pixels = frame.Pixels,
                    JpegBytes = frame.JpegBytes,
                    Metadata = new FrameMetadata(1.0f, new Rect(100, 50, 4, 4)),
                    Timestamp = frame.Timestamp,
                    Width = frame.Width,
                    Height = frame.Height,
                    Source = frame.Source
                }; // Frame covers screen region (100,50)-(104,54); rect (101,51,2,2)

        var result = PrivateModeCompositor.Composite(frame, Rects(new Rect(101, 51, 2, 2)));

        Assert.NotNull(result);
        var px = result!.Pixels;
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                var idx = (y * 4 + x) * 4;
                var inside = x >= 1 && x < 3 && y >= 1 && y < 3;
                if (inside)
                {
                    Assert.True(IsColor(px, idx, 42, 43, 44));
                }
                else
                {
                    Assert.True(IsBlack(px, idx));
                }
            }
        }
    }

    [Fact]
    public void JpegBytes_AreNeverCarriedThrough_TheyPredateTheMask()
    {
        var frame = Frame(4, 4, 1, 1, 1);
        var result = PrivateModeCompositor.Composite(frame, Rects(new Rect(0, 0, 4, 4)));

        // A stale JPEG of the full screen must never survive compositing.
        Assert.NotNull(result);
        Assert.Empty(result!.JpegBytes);
    }

    [Fact]
    public async Task SeamCompositeAsync_FailsClosed_WhenNoRectSourceExists()
    {
        // CaptureSourceContext carries no window bounds, so the interface seam
        // cannot prove which pixels belong to the target app: it must drop the
        // frame (null), never emit the full screen.
        IPrivateModeCompositor compositor = new PrivateModeCompositor();
        var frame = Frame(4, 4, 1, 2, 3);
        var source = new CaptureSourceContext
        {
            Kind = CaptureSourceKind.Window,
            ProcessName = "notepad",
            WindowHandle = 123
        };

        Assert.Null(await compositor.CompositeAsync(frame, source));
    }
}
