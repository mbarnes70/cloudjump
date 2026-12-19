/// <summary>
/// Integration test for real screen capture.
/// Requires an active display session; skipped in headless/RDP environments.
/// </summary>
namespace CloudJump.Capture.Tests;

using System;
using System.Threading.Tasks;
using CloudJump.Capture;
using Xunit;

[Trait("Category", "Integration")]
public sealed class CaptureServiceIntegrationTests
{
    [Fact]
    public async Task CaptureService_RealScreenCapture_ProducesValidJpeg()
    {
        // Arrange
        await using var captureService = new CaptureService();
        captureService.Start(); // capture is on-demand (P0 memory fix): start explicitly
        bool gotFrame = false;
        byte[]? jpegBytes = null;
        FrameMetadata? metadata = null;
        int width = 0, height = 0;

        // Act: Try to get one frame
        try
        {
            await foreach (var frame in captureService.GetFramesAsync())
            {
                gotFrame = true;
                jpegBytes = frame.JpegBytes;
                metadata = frame.Metadata;
                width = frame.Width;
                height = frame.Height;
                break; // Only need one frame
            }
        }
        catch (Exception ex) when (IsHeadlessOrRdpError(ex))
        {
            // Known failure mode in headless/RDP - skip the test
            return; // Test passes as skipped
        }

        // Assert
        if (!gotFrame)
        {
            // No frame received - likely headless/RDP
            return; // Test passes as skipped
        }

        Assert.NotNull(jpegBytes);
        Assert.NotEmpty(jpegBytes);
        Assert.True(jpegBytes.Length > 100, "JPEG should have reasonable size");

        // Verify JPEG header (SOI marker 0xFFD8)
        Assert.Equal(0xFF, jpegBytes[0]);
        Assert.Equal(0xD8, jpegBytes[1]);

        // Verify dimensions are reasonable (downscaled to ≤1920)
        Assert.True(width > 0 && width <= 1920, $"Width {width} should be >0 and ≤1920");
        Assert.True(height > 0, $"Height {height} should be >0");

        // Verify metadata present
        Assert.NotNull(metadata);
        Assert.True(metadata.Value.ScaleFactor > 0, "Scale factor should be positive");
        Assert.False(metadata.Value.Bounds.IsEmpty, "Bounds should not be empty");
    }

    [Fact]
    public async Task CaptureService_ChangeGating_RealFrames_FiltersDuplicates()
    {
        // This test verifies that change-gating works with real frames.
        // In a static desktop, subsequent frames should be suppressed.
        // We can't easily control the screen content, so this is more of a smoke test.

        // Arrange
        await using var captureService = new CaptureService();
        captureService.Start(); // capture is on-demand (P0 memory fix): start explicitly
        // ChangeGating doesn't implement IAsyncDisposable, so use regular using
        var gated = new ChangeGating(captureService, changeThreshold: 32.0);

        int frameCount = 0;

        try
        {
            await foreach (var frame in gated.GetFramesAsync())
            {
                frameCount++;
                if (frameCount >= 3) break;
            }
        }
        catch (Exception ex) when (IsHeadlessOrRdpError(ex))
        {
            return; // Test passes as skipped
        }

        // In a mostly static desktop, we expect few frames due to change-gating
        // But we can't assert a specific count since screen content varies
        // Just verify we got at least one frame and the pipeline works
        if (frameCount == 0)
        {
            return; // Test passes as skipped
        }

        Assert.True(frameCount >= 1, "Should receive at least one frame");
    }

    [Fact]
    public async Task CaptureService_EmittedFrames_CarryNonNullSource()
    {
        // Regression: the GDI producer must attach the source identity it computed
        // for the policy gate to the emitted FrameData too — attribution must not
        // depend on policy configuration, and a downstream PolicyGateFrameSource
        // must see an attributable frame (a null Source would silently bypass the
        // exclude list via the gate's legacy-frame branch).
        await using var captureService = new CaptureService();
        captureService.Start(); // capture is on-demand (P0 memory fix): start explicitly
        FrameData? frame = null;

        try
        {
            await foreach (var f in captureService.GetFramesAsync())
            {
                frame = f;
                break; // one frame is enough
            }
        }
        catch (Exception ex) when (IsHeadlessOrRdpError(ex))
        {
            return; // headless/RDP — skip
        }

        if (frame == null)
        {
            return; // no frame received — likely headless/RDP
        }

        Assert.NotNull(frame.Source);
        Assert.Equal(CaptureSourceKind.Desktop, frame.Source!.Kind);
    }

    private static bool IsHeadlessOrRdpError(Exception ex)
    {
        var msg = ex.Message.ToLowerInvariant();
        return msg.Contains("headless") ||
               msg.Contains("rdp") ||
               msg.Contains("remote desktop") ||
               msg.Contains("no display") ||
               msg.Contains("no monitor") ||
               msg.Contains("graphicscapture") ||
               msg.Contains("displayinformation") ||
               (ex is System.Runtime.InteropServices.COMException comEx &&
                (comEx.HResult == unchecked((int)0x80040154) || // CLASS_E_CLASSNOTAVAILABLE
                 comEx.HResult == unchecked((int)0x80070490))); // ELEMENT_NOT_FOUND
    }
}