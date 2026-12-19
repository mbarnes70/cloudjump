/// <summary>
/// Decorator-chain integration tests (P2-26, Phase 4 hardening): composes the full
/// capture pipeline over FakeFrameSource —
///   FakeFrameSource -> ChangeGating -> PolicyGateFrameSource -> PrivateModeFrameSource
/// (PrivateModeCompositor is invoked by PrivateModeFrameSource per frame) — and
/// asserts the chain composes end-to-end. Synthetic frames only; no real screen
/// capture. Every frame carries a timestamp >= 2 s after the previous one, so
/// ChangeGating force-emits all of them and emitted/drop counts are deterministic
/// (the gate's hash logic itself is covered by ChangeGatingTests).
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

public sealed class CaptureChainIntegrationTests
{
    private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Target rect on an 8x8 frame; Metadata.Bounds is (0,0,8,8), so it maps 1:1 to pixels.</summary>
    private static readonly Rect TargetRect = new Rect(2, 2, 4, 4);

    /// <summary>
    /// Builds the full chain over a fake source:
    /// fake -> change-gating -> policy gate -> private mode (which composites per frame).
    /// </summary>
    private static (PrivateModeFrameSource Priv, PolicyGateFrameSource Gate) BuildChain(FrameData[] frames)
    {
        var gate = new PolicyGateFrameSource(
            new ChangeGating(new FakeFrameSource(frames, TimeSpan.Zero), changeThreshold: 32.0),
            new PermissiveCapturePolicy());
        var priv = new PrivateModeFrameSource(gate);
        return (priv, gate);
    }

    /// <summary>Synthetic 8x8 solid-color frame; seq paces the timestamps 3 s apart (force-emit).</summary>
    private static FrameData Frame(int seq, byte r, byte g, byte b, CaptureSourceContext? source) =>
        new()
        {
            Pixels = FakeFrameSource.CreateSolidColorPixels(8, 8, r, g, b),
            JpegBytes = FakeFrameSource.CreateFakeJpeg(8, 8),
            Metadata = new FrameMetadata(1.0f, new Rect(0, 0, 8, 8)),
            Timestamp = T0.AddSeconds(seq * 3),
            Width = 8,
            Height = 8,
            Source = source
        };

    private static CaptureSourceContext ContextWithRects(params Rect[] rects) =>
        new()
        {
            Kind = CaptureSourceKind.Window,
            ProcessName = "notepad",
            WindowHandle = 42,
            TargetRects = rects
        };

    private static async Task<List<FrameData>> DrainAsync(IFrameSource src)
    {
        var list = new List<FrameData>();
        await foreach (var f in src.GetFramesAsync()) list.Add(f);
        return list;
    }

    private static bool IsOpaqueBlack(byte[] px, int i) =>
        px[i] == 0 && px[i + 1] == 0 && px[i + 2] == 0 && px[i + 3] == 255;

    private static bool IsBgra(byte[] px, int i, byte r, byte g, byte b) =>
        px[i] == b && px[i + 1] == g && px[i + 2] == r && px[i + 3] == 255;

    /// <summary>
    /// Asserts the compositor contract end-to-end: inside TargetRect the original
    /// color survives, everything else is opaque black, and the stale pre-mask JPEG
    /// is never carried through.
    /// </summary>
    private static void AssertMaskedToRect(FrameData f, byte r, byte g, byte b)
    {
        Assert.Empty(f.JpegBytes);
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var i = (y * 8 + x) * 4;
                var inside = x >= TargetRect.X && x < TargetRect.X + TargetRect.Width
                          && y >= TargetRect.Y && y < TargetRect.Y + TargetRect.Height;
                Assert.True(inside ? IsBgra(f.Pixels, i, r, g, b) : IsOpaqueBlack(f.Pixels, i),
                    $"pixel ({x},{y})");
            }
        }
    }

    // Private mode OFF: frames flow through the WHOLE chain untouched — same
    // instance, original pixels and JPEG — even though target rects are known.
    [Fact]
    public async Task PrivateOff_FramesFlowThroughWholeChain_Unmasked()
    {
        var f0 = Frame(0, 200, 100, 50, ContextWithRects(TargetRect));
        var f1 = Frame(1, 10, 20, 30, ContextWithRects(TargetRect));
        var f2 = Frame(2, 77, 88, 99, ContextWithRects(TargetRect));
        var (priv, gate) = BuildChain(new[] { f0, f1, f2 });
        priv.PrivateModeEnabled = false;

        var emitted = await DrainAsync(priv);

        Assert.Equal(3, emitted.Count); // change-gating force-emitted every frame
        Assert.Same(f0, emitted[0]);    // pass-through is the same instance, not a re-copy
        Assert.Same(f1, emitted[1]);
        Assert.Same(f2, emitted[2]);
        Assert.NotEmpty(emitted[0].JpegBytes);            // original JPEG survives when unmasked
        Assert.Equal(f0.JpegBytes, emitted[0].JpegBytes); // byte-identical content
        Assert.Equal(0, gate.RefusedFrameCount);
        Assert.Equal(0, priv.DroppedFrameCount);
    }

    // Private mode ON + known target rects: every emitted frame is masked — pixels
    // outside the rect are opaque black, pixels inside survive, stale JPEG cleared.
    [Fact]
    public async Task PrivateOn_KnownRects_EveryEmittedFrameMasked()
    {
        var colors = new (byte R, byte G, byte B)[] { (200, 100, 50), (10, 20, 30), (250, 251, 252) };
        var frames = new FrameData[3];
        for (var i = 0; i < 3; i++)
        {
            frames[i] = Frame(i, colors[i].R, colors[i].G, colors[i].B, ContextWithRects(TargetRect));
        }
        var (priv, gate) = BuildChain(frames);
        priv.PrivateModeEnabled = true;

        var emitted = await DrainAsync(priv);

        Assert.Equal(3, emitted.Count); // rects known for every frame: nothing dropped
        for (var i = 0; i < 3; i++)
        {
            Assert.NotSame(frames[i], emitted[i]); // masked output is a composited copy
            AssertMaskedToRect(emitted[i], colors[i].R, colors[i].G, colors[i].B);
        }
        Assert.Equal(0, gate.RefusedFrameCount);
        Assert.Equal(0, priv.DroppedFrameCount);
    }

    // Private mode ON + UNKNOWN rects (no source at all, source without rects,
    // stamped-but-empty rects): fail closed — nothing is emitted, and the drop is
    // observable via DroppedFrameCount (not via the policy gate).
    [Fact]
    public async Task PrivateOn_UnknownRects_FailClosed_DropIsObservable()
    {
        var frames = new[]
        {
            Frame(0, 255, 255, 255, null), // legacy frame, no source identity
            Frame(1, 10, 10, 10, new CaptureSourceContext
            {
                Kind = CaptureSourceKind.Window, ProcessName = "notepad", WindowHandle = 7
            }), // source present, rects never stamped
            Frame(2, 20, 20, 20, ContextWithRects()) // stamped but empty
        };
        var (priv, gate) = BuildChain(frames);
        priv.PrivateModeEnabled = true;

        var emitted = await DrainAsync(priv);

        Assert.Empty(emitted);                    // never emit the unmasked full screen
        Assert.Equal(3, priv.DroppedFrameCount);  // every unknown-rect frame dropped, counted
        Assert.Equal(0, gate.RefusedFrameCount);  // dropped by private mode, not by policy
    }

    // Mid-chain toggle off -> on -> off with frames in flight: no exception, and no
    // unmasked frame leaks while ON (frames processed while ON come out masked).
    [Fact]
    public async Task MidChainToggle_OffOnOff_NoUnmaskedLeakWhileOn()
    {
        var colors = new (byte R, byte G, byte B)[] { (200, 100, 50), (10, 20, 30), (77, 88, 99), (1, 2, 3) };
        var frames = new FrameData[4];
        for (var k = 0; k < 4; k++)
        {
            frames[k] = Frame(k, colors[k].R, colors[k].G, colors[k].B, ContextWithRects(TargetRect));
        }
        var (priv, gate) = BuildChain(frames); // starts with private mode OFF

        var collected = new List<FrameData>();
        var i = 0;
        await foreach (var f in priv.GetFramesAsync())
        {
            collected.Add(f);
            if (i == 0) priv.PrivateModeEnabled = true;       // frames 1-2 processed while ON
            else if (i == 2) priv.PrivateModeEnabled = false; // frame 3 processed while OFF
            i++;
        }

        Assert.Equal(4, collected.Count);
        Assert.Same(frames[0], collected[0]); // OFF: untouched pass-through
        AssertMaskedToRect(collected[1], colors[1].R, colors[1].G, colors[1].B); // ON: masked
        AssertMaskedToRect(collected[2], colors[2].R, colors[2].G, colors[2].B); // ON: masked
        Assert.Same(frames[3], collected[3]); // OFF again: untouched
        Assert.Equal(0, gate.RefusedFrameCount);
        Assert.Equal(0, priv.DroppedFrameCount);
    }

    // Composition failure mid-chain: a degenerate frame the compositor refuses
    // (zero-size, rects known so the refusal is genuinely the compositor's) is
    // dropped; the chain stays alive for subsequent frames.
    [Fact]
    public async Task CompositionFailure_DegenerateFrameDropped_ChainStaysAlive()
    {
        var good1 = Frame(0, 200, 100, 50, ContextWithRects(TargetRect));
        var degenerate = new FrameData
        {
            Pixels = Array.Empty<byte>(),
            JpegBytes = FakeFrameSource.CreateFakeJpeg(8, 8),
            Metadata = new FrameMetadata(1.0f, new Rect(0, 0, 8, 8)),
            Timestamp = T0.AddSeconds(3),
            Width = 0, // compositor refuses: nothing to composite
            Height = 0,
            Source = ContextWithRects(TargetRect)
        };
        var good2 = Frame(2, 10, 20, 30, ContextWithRects(TargetRect));
        var (priv, gate) = BuildChain(new[] { good1, degenerate, good2 });
        priv.PrivateModeEnabled = true;

        var emitted = await DrainAsync(priv);

        Assert.Equal(2, emitted.Count);             // the bad frame never reaches the output
        AssertMaskedToRect(emitted[0], 200, 100, 50); // chain still composites before the failure
        AssertMaskedToRect(emitted[1], 10, 20, 30);   // ...and after it: chain stayed alive
        Assert.Equal(1, priv.DroppedFrameCount);     // observed as a private-mode drop
        Assert.Equal(0, gate.RefusedFrameCount);
    }

    // Policy enforcement composes with masking: a hard-refused process (terminal)
    // is dropped by the gate BEFORE any masking work — even under a permissive
    // policy and while private mode is ON — and surrounding frames still flow.
    [Fact]
    public async Task HardRefusedProcess_DroppedBeforeMasking_ChainStaysAlive()
    {
        var ok1 = Frame(0, 200, 100, 50, ContextWithRects(TargetRect));
        var refused = Frame(1, 99, 99, 99, new CaptureSourceContext
        {
            Kind = CaptureSourceKind.Window,
            ProcessName = "WindowsTerminal", // always refused (DESIGN.md §6.1), rects known
            WindowHandle = 7,
            TargetRects = new[] { TargetRect }
        });
        var ok2 = Frame(2, 10, 20, 30, ContextWithRects(TargetRect));
        var (priv, gate) = BuildChain(new[] { ok1, refused, ok2 });
        priv.PrivateModeEnabled = true;

        var emitted = await DrainAsync(priv);

        Assert.Equal(2, emitted.Count);
        AssertMaskedToRect(emitted[0], 200, 100, 50);
        AssertMaskedToRect(emitted[1], 10, 20, 30);
        Assert.Equal(1, gate.RefusedFrameCount); // dropped by the policy gate...
        Assert.Equal(0, priv.DroppedFrameCount); // ...not by private-mode masking
    }
}