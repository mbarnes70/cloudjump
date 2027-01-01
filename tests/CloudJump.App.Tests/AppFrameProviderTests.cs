/// <summary>
/// P2-35: Tests for AppFrameProvider.
/// Verifies frames flow when private mode is off, frames are dropped when
/// private mode is on (fail-closed), and capture is stopped on dispose.
/// </summary>
namespace CloudJump.App.Tests;

using CloudJump.App;
using CloudJump.Brain.Planner;
using CloudJump.Capture;
using Xunit;

public class AppFrameProviderTests
{
    /// <summary>
    /// Test: Frames flow when private mode is off.
    /// </summary>
    [Fact]
    public async Task FramesFlow_WhenPrivateModeOff()
    {
        // Arrange: Create a test source with 3 frames
        var source = new TestFrameSource(
            TestFrameSource.CreateFrame(width: 1920, height: 1080),
            TestFrameSource.CreateFrame(width: 1920, height: 1080),
            TestFrameSource.CreateFrame(width: 1920, height: 1080));

        // Act: Create provider with private mode OFF
        using var provider = new AppFrameProvider(source, privateModeEnabled: false);

        // Wait for a frame to be captured
        await Task.Delay(500);

        // Assert: GetLatestFrameAsync returns a base64-encoded frame
        var frameB64 = await provider.GetLatestFrameAsync(CancellationToken.None);
        
        Assert.NotNull(frameB64);
        Assert.NotEmpty(frameB64);
        
        // Verify it's valid base64
        var decoded = Convert.FromBase64String(frameB64);
        Assert.True(decoded.Length > 0);
    }

    /// <summary>
    /// Test: Frame metadata is available when a frame has been captured.
    /// </summary>
    [Fact]
    public async Task FrameMetadata_IsAvailable_WhenFrameCaptured()
    {
        // Arrange: Create a test source with frames
        var source = new TestFrameSource(
            TestFrameSource.CreateFrame(width: 1280, height: 720, scaleFactor: 1.5f));

        // Act: Create provider and wait for frame
        using var provider = new AppFrameProvider(source, privateModeEnabled: false);
        await Task.Delay(500);

        var metadata = await provider.GetFrameMetadataAsync(CancellationToken.None);
        
        // Assert: Metadata matches the frame we sent
        Assert.NotNull(metadata);
        Assert.Equal(1280, metadata!.Width);
        Assert.Equal(720, metadata.Height);
        Assert.Equal(1.5, metadata.ScaleFactor);
    }

    /// <summary>
    /// Test: No frame returns null.
    /// </summary>
    [Fact]
    public async Task NoFrame_ReturnsNull()
    {
        // Arrange: Create an empty source (no frames)
        var source = new TestFrameSource();

        // Act: Create provider and immediately query
        using var provider = new AppFrameProvider(source, privateModeEnabled: false);
        
        var frameB64 = await provider.GetLatestFrameAsync(CancellationToken.None);
        
        // Assert: No frame yet
        Assert.Null(frameB64);
    }

    /// <summary>
    /// Test: Private mode ON with no rect provider drops frames (fail-closed).
    /// </summary>
    [Fact]
    public async Task PrivateModeOn_NoRectProvider_FramesDropped()
    {
        // Arrange: Create a source that would emit frames
        var source = new TestFrameSource(
            TestFrameSource.CreateFrame(),
            TestFrameSource.CreateFrame());

        // Act: Create provider with private mode ON but no rect provider
        using var provider = new AppFrameProvider(
            source, 
            privateModeEnabled: true, 
            rectProvider: null); // No rects provided
        
        // Wait - PrivateModeFrameSource with no rects should drop all frames
        await Task.Delay(500);
        
        var frameB64 = await provider.GetLatestFrameAsync(CancellationToken.None);
        
        // Assert: No frames should flow through (fail-closed)
        Assert.Null(frameB64);
    }

    /// <summary>
    /// Test: Dispose stops the frame consumer.
    /// </summary>
    [Fact]
    public async Task Dispose_StopsFrameConsumer()
    {
        // Arrange: Create a source with frames
        var source = new TestFrameSource(
            TestFrameSource.CreateFrame(),
            TestFrameSource.CreateFrame());

        // Act: Create provider, get a frame, then dispose
        var provider = new AppFrameProvider(source, privateModeEnabled: false);
        await Task.Delay(500);
        
        var frameBefore = await provider.GetLatestFrameAsync(CancellationToken.None);
        Assert.NotNull(frameBefore);
        
        // Dispose the provider
        provider.Dispose();
        
        // Assert: After dispose, GetLatestFrameAsync returns null
        var frameAfter = await provider.GetLatestFrameAsync(CancellationToken.None);
        Assert.Null(frameAfter);
    }

    /// <summary>
    /// Test: Dispose is idempotent (calling twice doesn't throw).
    /// </summary>
    [Fact]
    public void Dispose_IsIdempotent()
    {
        // Arrange: Create a source and provider
        var source = new TestFrameSource(TestFrameSource.CreateFrame());
        var provider = new AppFrameProvider(source, privateModeEnabled: false);

        // Act: Dispose twice
        provider.Dispose();
        var ex = Record.Exception(() => provider.Dispose());

        // Assert: No exception
        Assert.Null(ex);
    }

    /// <summary>
    /// Regression test for UT-D (P0): AppFrameProvider must not dispose the borrowed
    /// CaptureService, allowing it to be reused for subsequent runs.
    /// Verifies: dispose AppFrameProvider -> create new AppFrameProvider with same
    /// CaptureService -> no ObjectDisposedException or InvalidOperationException.
    /// </summary>
    [Fact]
    public void CaptureService_CanBeReused_AfterAppFrameProviderDisposed()
    {
        // Arrange: Create a real CaptureService (not a test source)
        var captureService = new CaptureService();

        // Act 1: Create first provider (starts capture), then dispose it
        var provider1 = new AppFrameProvider(captureService, privateModeEnabled: false);
        provider1.Dispose();

        // Act 2: Create second provider with SAME CaptureService
        // This must not throw ObjectDisposedException (if capture was disposed)
        // or InvalidOperationException (if capture was stopped)
        var provider2 = new AppFrameProvider(captureService, privateModeEnabled: false);

        // Assert: Second provider constructed successfully; capture is still usable
        // (In headless environments, frames may not flow, but construction must succeed)
        Assert.NotNull(provider2);

        // Cleanup
        provider2.Dispose();
        captureService.Dispose();
    }
}
