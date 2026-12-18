/// <summary>
/// Unit tests for the ChangeGating logic: suppress/emit/timeout behavior.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

public sealed class ChangeGatingTests
{
    [Fact]
    public async Task FirstFrame_AlwaysEmits()
    {
        // Arrange
        var source = FakeFrameSource.CreateSolidColor(100, 100, 255, 0, 0, 1);
        var gate = new ChangeGating(source);

        // Act
        var frames = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            frames.Add(frame);
        }

        // Assert
        Assert.Single(frames);
    }

    [Fact]
    public async Task IdenticalFrames_AfterFirst_AreSuppressed()
    {
        // Arrange: 5 identical frames
        var source = FakeFrameSource.CreateSolidColor(100, 100, 255, 0, 0, 5);
        var gate = new ChangeGating(source, changeThreshold: 32.0);

        // Act
        var frames = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            frames.Add(frame);
        }

        // Assert: Only first frame should be emitted
        Assert.Single(frames);
    }

    [Fact]
    public async Task ChangedFrame_BeyondThreshold_Emits()
    {
        // Arrange: alternating checkerboard patterns (large hash difference)
        var source = FakeFrameSource.CreateAlternatingPatterns(100, 100, 6);
        var gate = new ChangeGating(source, changeThreshold: 32.0);

        // Act
        var frames = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            frames.Add(frame);
        }

        // Assert: All frames should emit because each alternation exceeds threshold
        Assert.Equal(6, frames.Count);
    }

    [Fact]
    public async Task ForceEmit_AfterTwoSeconds_WorksWithInjectedClock()
    {
        // Arrange: identical frames but with fake time advancing >2s between frames
        var fakeTime = new FakeTimeProvider(DateTime.UtcNow);
        var source = FakeFrameSource.CreateWithTimeProvider(
            100, 100,
            fakeTime,
            tp => new FrameData
            {
                Pixels = FakeFrameSource.CreateCheckerboardPixels(100, 100, 255, 0, 0, 50),
                JpegBytes = FakeFrameSource.CreateFakeJpeg(100, 100),
                Metadata = new FrameMetadata(1.0f, new Rect(0, 0, 100, 100)),
                Timestamp = tp.UtcNow,
                Width = 100,
                Height = 100
            },
            4,
            TimeSpan.FromSeconds(1) // 1s between frames
        );
        var gate = new ChangeGating(source, changeThreshold: 32.0, timeProvider: fakeTime);

        // Act
        var emittedFrames = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            emittedFrames.Add(frame);
        }

        // Assert: Frame 1 (first), Frame 3 (>2s since frame 1) should emit
        // Frame 0 at t=0: emits (first)
        // Frame 1 at t=1s: suppressed (<2s, no change)
        // Frame 2 at t=2s: emits (>2s since last emit at t=0)
        // Frame 3 at t=3s: suppressed (<2s since t=2)
        Assert.Equal(2, emittedFrames.Count); // First and third (index 0 and 2)
    }

    [Fact]
    public async Task ForceEmit_ExactlyAtTwoSeconds_Emits()
    {
        // Arrange: identical frames with exactly 2s gap
        var fakeTime = new FakeTimeProvider(DateTime.UtcNow);
        var source = FakeFrameSource.CreateWithTimeProvider(
            100, 100,
            fakeTime,
            tp => new FrameData
            {
                Pixels = FakeFrameSource.CreateCheckerboardPixels(100, 100, 255, 0, 0, 50),
                JpegBytes = FakeFrameSource.CreateFakeJpeg(100, 100),
                Metadata = new FrameMetadata(1.0f, new Rect(0, 0, 100, 100)),
                Timestamp = tp.UtcNow,
                Width = 100,
                Height = 100
            },
            3,
            TimeSpan.FromSeconds(2) // Exactly 2s between frames
        );
        var gate = new ChangeGating(source, changeThreshold: 32.0, timeProvider: fakeTime);

        // Act
        var emittedFrames = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            emittedFrames.Add(frame);
        }

        // Assert: All 3 frames should emit (first, then >2s, then >2s)
        Assert.Equal(3, emittedFrames.Count);
    }

    [Fact]
    public async Task Reset_ClearsState_AllowsReEmit()
    {
        // Arrange
        var source = FakeFrameSource.CreateSolidColor(100, 100, 255, 0, 0, 3);
        var gate = new ChangeGating(source);

        // Act - first pass
        var frames1 = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            frames1.Add(frame);
        }

        // Reset and second pass
        gate.Reset();
        var frames2 = new List<FrameData>();
        await foreach (var frame in gate.GetFramesAsync())
        {
            frames2.Add(frame);
        }

        // Assert: Both passes emit first frame
        Assert.Single(frames1);
        Assert.Single(frames2);
    }
}