namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

/// <summary>
/// CJ-P2-6: the default Hamming-distance threshold must be low enough that real
/// UI changes pass. The old default (32 of 64 bits) suppressed almost every real
/// change; the new default is 6. Existing gating tests keep their EXPLICIT
/// thresholds (they guard configurability); these tests guard the default.
/// </summary>
public class ChangeGatingThresholdTests
{
    // 64x64 frames laid out as 8x8 blocks: AverageHash's 8x8 grid maps exactly
    // one cell per block, so flipping k blocks flips exactly k hash bits
    // (asserted at runtime below — the fixture is self-verifying).
    private const int FrameSize = 64;
    private const byte DarkLevel = 40;
    private const byte BrightLevel = 200;
    private const int BrightBlocks = 8; // -> Hamming distance 8: > new default (6), < old default (32)

    private static FrameData MakeBlockFrame(bool brightFirstBlocks, DateTime timestamp)
    {
        var pixels = new byte[FrameSize * FrameSize * 4];
        for (var by = 0; by < 8; by++)
        {
            for (var bx = 0; bx < 8; bx++)
            {
                var blockIdx = by * 8 + bx;
                var level = (brightFirstBlocks && blockIdx < BrightBlocks) ? BrightLevel : DarkLevel;
                for (var py = 0; py < 8; py++)
                {
                    for (var px = 0; px < 8; px++)
                    {
                        var idx = ((by * 8 + py) * FrameSize + (bx * 8 + px)) * 4;
                        pixels[idx] = level;     // B
                        pixels[idx + 1] = level; // G
                        pixels[idx + 2] = level; // R
                        pixels[idx + 3] = 255;   // A
                    }
                }
            }
        }

        return new FrameData
        {
            Pixels = pixels,
            Width = FrameSize,
            Height = FrameSize,
            Timestamp = timestamp // explicit: no wall-clock dependency, no 2s force-emit
        };
    }

    [Fact]
    public void DefaultChangeThreshold_IsBoundedLow()
    {
        // Review fix spec: lower the default to ~4-8, keep it configurable.
        Assert.Equal(6.0, ChangeGating.DefaultChangeThreshold);
        Assert.InRange(ChangeGating.DefaultChangeThreshold, 4.0, 8.0);
    }

    [Fact]
    public async Task DefaultThreshold_ModestChange_Emits_OldDefaultWouldSuppress()
    {
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var frames = new List<FrameData>
        {
            MakeBlockFrame(brightFirstBlocks: false, t0),                  // 0: first — always emits
            MakeBlockFrame(brightFirstBlocks: true, t0.AddMilliseconds(100)),  // 1: modest change
            MakeBlockFrame(brightFirstBlocks: true, t0.AddMilliseconds(200)),  // 2: identical
            MakeBlockFrame(brightFirstBlocks: true, t0.AddMilliseconds(300))   // 3: identical
        };

        // Self-verifying fixture: the "modest change" really sits between the
        // new default (6) and the old default (32).
        var distance = AverageHash.HammingDistance(
            AverageHash.Compute(frames[0].Pixels, frames[0].Width, frames[0].Height),
            AverageHash.Compute(frames[1].Pixels, frames[1].Width, frames[1].Height));
        Assert.Equal(BrightBlocks, distance);
        Assert.True(distance < 32, "fixture must stay below the OLD default");
        Assert.True(distance >= ChangeGating.DefaultChangeThreshold, "fixture must pass the NEW default");

        var source = new FakeFrameSource(frames, TimeSpan.Zero);

        // NEW default: first frame + the modest change pass; identical frames suppressed.
        var defaultGate = new ChangeGating(source);
        var defaultEmitted = new List<FrameData>();
        await foreach (var frame in defaultGate.GetFramesAsync())
        {
            defaultEmitted.Add(frame);
        }
        Assert.Equal(2, defaultEmitted.Count);

        // OLD default (32): the modest change would have been suppressed — this is
        // exactly the degradation CJ-P2-6 fixes.
        var oldGate = new ChangeGating(source, changeThreshold: 32.0);
        var oldEmitted = new List<FrameData>();
        await foreach (var frame in oldGate.GetFramesAsync())
        {
            oldEmitted.Add(frame);
        }
        Assert.Single(oldEmitted);
    }

    [Fact]
    public async Task ExplicitThreshold_StillHonored_AboveAndBelowDefault()
    {
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var frames = new List<FrameData>
        {
            MakeBlockFrame(brightFirstBlocks: false, t0),
            MakeBlockFrame(brightFirstBlocks: true, t0.AddMilliseconds(100))
        };
        var source = new FakeFrameSource(frames, TimeSpan.Zero);

        // Threshold above the fixture distance: only the first frame emits.
        var highGate = new ChangeGating(source, changeThreshold: 16.0);
        var highEmitted = new List<FrameData>();
        await foreach (var frame in highGate.GetFramesAsync())
        {
            highEmitted.Add(frame);
        }
        Assert.Single(highEmitted);

        // Threshold at/below the fixture distance: both emit.
        var lowGate = new ChangeGating(source, changeThreshold: ChangeGating.DefaultChangeThreshold);
        var lowEmitted = new List<FrameData>();
        await foreach (var frame in lowGate.GetFramesAsync())
        {
            lowEmitted.Add(frame);
        }
        Assert.Equal(2, lowEmitted.Count);
    }
}