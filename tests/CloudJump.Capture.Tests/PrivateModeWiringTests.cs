/// <summary>
/// Wiring tests for private-mode enforcement (P2-22, Phase 4): PrivateModeFrameSource
/// + CaptureSourceContext.TargetRects. Synthetic frames only — no real screen capture.
/// (a) on + known rects → only rect pixels survive; (b) on + no rects → dropped
/// (fail closed); (c) off → passes through unmasked.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

public sealed class PrivateModeWiringTests
{
    private static FrameData Frame(byte r, byte g, byte b, CaptureSourceContext? source = null, int w = 8, int h = 8) =>
        new()
        {
            Pixels = FakeFrameSource.CreateSolidColorPixels(w, h, r, g, b),
            JpegBytes = FakeFrameSource.CreateFakeJpeg(w, h),
            Metadata = new FrameMetadata(1.0f, new Rect(0, 0, w, h)),
            Timestamp = DateTime.UtcNow,
            Width = w,
            Height = h,
            Source = source
        };

    private static async Task<List<FrameData>> DrainAsync(PrivateModeFrameSource wire)
    {
        var list = new List<FrameData>();
        await foreach (var f in wire.GetFramesAsync()) list.Add(f);
        return list;
    }

    private static bool IsBlack(byte[] px, int i) => px[i] == 0 && px[i + 1] == 0 && px[i + 2] == 0 && px[i + 3] == 255;

    private static bool IsColor(byte[] px, int i, byte r, byte g, byte b) =>
        px[i] == b && px[i + 1] == g && px[i + 2] == r && px[i + 3] == 255;

    private static void AssertMaskedToRect(FrameData m, int w, int h, Rect rect, byte r, byte g, byte b)
    {
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 4;
                var inside = x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height;
                Assert.True(inside ? IsColor(m.Pixels, idx, r, g, b) : IsBlack(m.Pixels, idx), $"pixel ({x},{y})");
            }
        }
    }

    // (a) private mode on + rects stamped on the source context → masked output.
    [Fact]
    public async Task PrivateOn_RectsOnSourceContext_OnlyRectSurvives()
    {
        var source = new CaptureSourceContext
        {
            Kind = CaptureSourceKind.Window,
            ProcessName = "notepad",
            WindowHandle = 42,
            TargetRects = new[] { new Rect(2, 2, 4, 4) }
        };
        var wire = new PrivateModeFrameSource(
            new FakeFrameSource(new[] { Frame(200, 100, 50, source) }, TimeSpan.Zero));
        wire.PrivateModeEnabled = true;

        var emitted = await DrainAsync(wire);

        Assert.Single(emitted);
        Assert.Empty(emitted[0].JpegBytes); // stale full-screen JPEG never survives
        AssertMaskedToRect(emitted[0], 8, 8, new Rect(2, 2, 4, 4), 200, 100, 50);
        Assert.Equal(0, wire.DroppedFrameCount);
    }

    // (a) private mode on + rects from the provider delegate (source carries none).
    [Fact]
    public async Task PrivateOn_RectsFromProvider_OnlyRectSurvives()
    {
        var source = new CaptureSourceContext { Kind = CaptureSourceKind.Window, ProcessName = "notepad", WindowHandle = 7 };
        CaptureSourceContext? seen = null;
        var wire = new PrivateModeFrameSource(
            new FakeFrameSource(new[] { Frame(10, 20, 30, source) }, TimeSpan.Zero),
            s => { seen = s; return new[] { new Rect(0, 0, 8, 8) }; });
        wire.PrivateModeEnabled = true;

        var emitted = await DrainAsync(wire);

        Assert.Single(emitted);
        Assert.Same(source, seen); // provider receives the frame's source context
        for (var i = 0; i < emitted[0].Pixels.Length; i += 4)
        {
            Assert.True(IsColor(emitted[0].Pixels, i, 10, 20, 30)); // full-frame rect: nothing masked
        }
    }

    // (b) private mode on + NO rects anywhere → frame dropped (fail closed).
    [Fact]
    public async Task PrivateOn_NoRects_FrameDropped_FailClosed()
    {
        var wire = new PrivateModeFrameSource(
            new FakeFrameSource(new[] { Frame(255, 255, 255) }, TimeSpan.Zero)); // legacy frame, no Source
        wire.PrivateModeEnabled = true;

        var emitted = await DrainAsync(wire);

        Assert.Empty(emitted); // never emit the unmasked full screen
        Assert.Equal(1, wire.DroppedFrameCount);
    }

    [Fact]
    public async Task PrivateOn_ProviderReturnsNull_OrEmpty_FrameDropped()
    {
        var frame = Frame(1, 2, 3, new CaptureSourceContext { Kind = CaptureSourceKind.Window }, 4, 4);

        var nullProvider = new PrivateModeFrameSource(
            new FakeFrameSource(new[] { frame }, TimeSpan.Zero), _ => null);
        nullProvider.PrivateModeEnabled = true;
        Assert.Empty(await DrainAsync(nullProvider));
        Assert.Equal(1, nullProvider.DroppedFrameCount);

        var emptyProvider = new PrivateModeFrameSource(
            new FakeFrameSource(new[] { frame }, TimeSpan.Zero), _ => Array.Empty<Rect>());
        emptyProvider.PrivateModeEnabled = true;
        Assert.Empty(await DrainAsync(emptyProvider));
        Assert.Equal(1, emptyProvider.DroppedFrameCount);
    }

    [Fact]
    public async Task PrivateOn_StampedRectsEmpty_FallsBackToProvider_ThenDropsIfNothing()
    {
        var frame = Frame(9, 9, 9, new CaptureSourceContext { TargetRects = Array.Empty<Rect>() }, 4, 4);

        // Stamped-but-empty rects + no provider → fail closed.
        var noProvider = new PrivateModeFrameSource(new FakeFrameSource(new[] { frame }, TimeSpan.Zero));
        noProvider.PrivateModeEnabled = true;
        Assert.Empty(await DrainAsync(noProvider));

        // Stamped-but-empty rects + working provider → provider rects are used.
        var withProvider = new PrivateModeFrameSource(
            new FakeFrameSource(new[] { frame }, TimeSpan.Zero), _ => new[] { new Rect(1, 1, 2, 2) });
        withProvider.PrivateModeEnabled = true;
        var emitted = await DrainAsync(withProvider);
        Assert.Single(emitted);
        AssertMaskedToRect(emitted[0], 4, 4, new Rect(1, 1, 2, 2), 9, 9, 9);
    }

    // (b) edge: known rects but compositor refuses the frame (malformed buffer) → dropped.
    [Fact]
    public async Task PrivateOn_MalformedFrame_Dropped()
    {
        var frame = new FrameData
        {
            Pixels = new byte[10], // too short for 4x4 BGRA
            Width = 4,
            Height = 4,
            Metadata = new FrameMetadata(1.0f, new Rect(0, 0, 4, 4)),
            Source = new CaptureSourceContext { TargetRects = new[] { new Rect(0, 0, 4, 4) } }
        };
        var wire = new PrivateModeFrameSource(new FakeFrameSource(new[] { frame }, TimeSpan.Zero));
        wire.PrivateModeEnabled = true;

        Assert.Empty(await DrainAsync(wire));
        Assert.Equal(1, wire.DroppedFrameCount);
    }

    // (c) private mode off → frame passes through unmasked, untouched.
    [Fact]
    public async Task PrivateOff_FramePassesThroughUnmasked()
    {
        var frame = Frame(77, 88, 99);
        var wire = new PrivateModeFrameSource(new FakeFrameSource(new[] { frame }, TimeSpan.Zero));
        // PrivateModeEnabled defaults to false; even with rects available, nothing is masked.
        wire.PrivateModeEnabled = false;

        var emitted = await DrainAsync(wire);

        Assert.Single(emitted);
        Assert.Same(frame, emitted[0]); // same instance: pass-through, not a copy
        Assert.Equal(0, wire.DroppedFrameCount);
    }

    [Fact]
    public async Task PrivateOff_ToggledOnMidStream_SubsequentFramesMasked()
    {
        var frames = new[] { Frame(1, 1, 1), Frame(2, 2, 2) };
        var wire = new PrivateModeFrameSource(
            new FakeFrameSource(frames, TimeSpan.Zero), _ => new[] { new Rect(0, 0, 2, 2) });

        var collected = new List<FrameData>();
        var i = 0;
        await foreach (var f in wire.GetFramesAsync())
        {
            collected.Add(f);
            if (i++ == 0) wire.PrivateModeEnabled = true; // takes effect for frames read afterwards
        }

        Assert.Equal(2, collected.Count);
        Assert.Same(frames[0], collected[0]); // off: untouched
        AssertMaskedToRect(collected[1], 8, 8, new Rect(0, 0, 2, 2), 2, 2, 2); // on: masked
    }
}