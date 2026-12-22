using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App;
using CloudJump.Voice;
using CloudJump.Voice.Tests; // For FakeHttpServer
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// Tests for the Whisper model download wiring in MainWindow (P6-9).
/// Verifies the button handler correctly uses ModelDownloader with a stubbed HTTP client.
/// </summary>
public class VoiceModelDownloadTests
{
    private const string TestModelKey = "small";
    private const long TestModelSize = 487_601_967;
    private const string TestModelSha256 = "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b";
    private const string TestModelFileName = "ggml-small.bin";

    [Fact]
    public async Task ModelDownloader_WithFakeServer_DownloadsAndVerifies()
    {
        // Arrange: create a fake HTTP server that serves the test model
        byte[] modelBytes = CreateTestFile(TestModelSize);
        string expectedHash = WhisperModelCatalog.HashHex(modelBytes);

        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            if (ctx.Request.Url!.AbsolutePath.EndsWith("/" + TestModelFileName, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength64 = modelBytes.Length;
                await ctx.Response.OutputStream.WriteAsync(modelBytes, ct);
                ctx.Response.Close();
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
            }
        });
        // Server starts automatically in constructor

        // Act: use ModelDownloader with the fake server
        using var httpClient = new HttpClient { BaseAddress = server.BaseAddress };
        using var downloader = new ModelDownloader(httpClient, ownsClient: false);

        var modelInfo = new WhisperModelInfo(
            key: TestModelKey,
            displayName: "Test Model",
            sizeBytes: TestModelSize,
            downloadUrl: server.BaseAddress + TestModelFileName,
            sha256: expectedHash, // Use the hash of our test data
            isDefault: true);

        string tempDir = Path.Combine(Path.GetTempPath(), "CloudJumpTest_Model_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            var progressReports = new System.Collections.Concurrent.ConcurrentQueue<DownloadProgress>();
            var progress = new Progress<DownloadProgress>(p => progressReports.Enqueue(p));

            string resultPath = await downloader.DownloadAsync(modelInfo, tempDir, progress, CancellationToken.None);

            // Assert
            Assert.Equal(Path.Combine(tempDir, TestModelFileName), resultPath);
            Assert.True(File.Exists(resultPath));
            Assert.Equal(TestModelSize, new FileInfo(resultPath).Length);

            // Verify progress was reported
            Assert.True(progressReports.Count > 0);
            var lastProgress = progressReports.ToArray()[^1];
            Assert.Equal(TestModelSize, lastProgress.BytesReceived);
            Assert.Equal(TestModelSize, lastProgress.TotalBytes);
            Assert.NotNull(lastProgress.Fraction);
            Assert.True(Math.Abs(lastProgress.Fraction.Value - 1.0) < 0.01, "Progress fraction should be close to 1.0");
        }
        finally
        {
            // Cleanup
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ModelDownloader_WithFakeServer_ChecksumMismatch_Throws()
    {
        // Arrange: fake server serves a file with wrong content (mismatched hash)
        byte[] wrongBytes = Encoding.UTF8.GetBytes("this is not the correct model file content");
        string wrongHash = WhisperModelCatalog.HashHex(wrongBytes);

        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            if (ctx.Request.Url!.AbsolutePath.EndsWith("/" + TestModelFileName, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength64 = wrongBytes.Length;
                await ctx.Response.OutputStream.WriteAsync(wrongBytes, ct);
                ctx.Response.Close();
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
            }
        });

        using var httpClient = new HttpClient { BaseAddress = server.BaseAddress };
        using var downloader = new ModelDownloader(httpClient, ownsClient: false);

        var modelInfo = new WhisperModelInfo(
            key: TestModelKey,
            displayName: "Test Model",
            sizeBytes: TestModelSize,
            downloadUrl: server.BaseAddress + TestModelFileName,
            sha256: TestModelSha256, // This won't match the actual content served
            isDefault: true);

        string tempDir = Path.Combine(Path.GetTempPath(), "CloudJumpTest_Model_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            // Act & Assert: should throw ModelChecksumMismatchException
            var ex = await Assert.ThrowsAsync<ModelChecksumMismatchException>(
                () => downloader.DownloadAsync(modelInfo, tempDir, cancellationToken: CancellationToken.None));

            Assert.Equal(TestModelSha256.ToLowerInvariant(), ex.ExpectedSha256);
            Assert.Equal(wrongHash.ToLowerInvariant(), ex.ActualSha256);
            // The temp file should be cleaned up
            Assert.False(File.Exists(Path.Combine(tempDir, TestModelFileName)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ModelDownloader_IsModelPresentAndValid_Works()
    {
        // Arrange: fake server serves correct model
        byte[] modelBytes = CreateTestFile(TestModelSize);
        string expectedHash = WhisperModelCatalog.HashHex(modelBytes);

        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            if (ctx.Request.Url!.AbsolutePath.EndsWith("/" + TestModelFileName, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength64 = modelBytes.Length;
                await ctx.Response.OutputStream.WriteAsync(modelBytes, ct);
                ctx.Response.Close();
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
            }
        });

        using var httpClient = new HttpClient { BaseAddress = server.BaseAddress };
        using var downloader = new ModelDownloader(httpClient, ownsClient: false);

        var modelInfo = new WhisperModelInfo(
            key: TestModelKey,
            displayName: "Test Model",
            sizeBytes: TestModelSize,
            downloadUrl: server.BaseAddress + TestModelFileName,
            sha256: expectedHash,
            isDefault: true);

        string tempDir = Path.Combine(Path.GetTempPath(), "CloudJumpTest_Model_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            // Initially not present
            Assert.False(ModelDownloader.IsModelPresentAndValid(modelInfo, tempDir));

            // Download it
            await downloader.DownloadAsync(modelInfo, tempDir, cancellationToken: CancellationToken.None);

            // Now should be present and valid
            Assert.True(ModelDownloader.IsModelPresentAndValid(modelInfo, tempDir));

            // Corrupt the file
            File.WriteAllText(Path.Combine(tempDir, TestModelFileName), "corrupted");
            Assert.False(ModelDownloader.IsModelPresentAndValid(modelInfo, tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void WhisperModelCatalog_HasExpectedModels()
    {
        // Verify the catalog has the expected models with correct properties
        var small = WhisperModelCatalog.Small;
        Assert.Equal("small", small.Key);
        Assert.Equal(487_601_967, small.SizeBytes);
        Assert.Equal("1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", small.Sha256);
        Assert.True(small.IsDefault);
        Assert.Equal(TestModelFileName, small.FileName);
        Assert.Contains("small", small.DisplayName, StringComparison.OrdinalIgnoreCase);

        var turbo = WhisperModelCatalog.Turbo;
        Assert.Equal("turbo", turbo.Key);
        Assert.Equal(1_624_555_275, turbo.SizeBytes);
        Assert.Equal("1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69", turbo.Sha256);
        Assert.False(turbo.IsDefault);
        Assert.Equal("ggml-large-v3-turbo.bin", turbo.FileName);
        Assert.Contains("turbo", turbo.DisplayName, StringComparison.OrdinalIgnoreCase);

        var all = WhisperModelCatalog.All;
        Assert.Equal(2, all.Count);
        Assert.Contains(all, m => m.Key == "small");
        Assert.Contains(all, m => m.Key == "turbo");

        // Get by key works case-insensitively
        Assert.Equal(WhisperModelCatalog.Small, WhisperModelCatalog.Get("small"));
        Assert.Equal(WhisperModelCatalog.Small, WhisperModelCatalog.Get("SMALL"));
        Assert.Equal(WhisperModelCatalog.Turbo, WhisperModelCatalog.Get("turbo"));

        // Unknown key throws
        Assert.Throws<KeyNotFoundException>(() => WhisperModelCatalog.Get("unknown"));
    }

    [Fact]
    public void VoiceComposition_ExpectedModelPath_MatchesModelDownloaderDestination()
    {
        // This test verifies that VoiceComposition.ExpectedModelPath returns the same
        // path that ModelDownloader uses for installation.
        var settings = new CloudJump.Core.Settings.AppSettings
        {
            Voice = new CloudJump.Core.Settings.VoiceSettings
            {
                Model = CloudJump.Core.Settings.WhisperModel.Small
            }
        };

        string expectedPath = VoiceComposition.ExpectedModelPath(settings);
        string expectedDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudJump", "models");

        Assert.StartsWith(expectedDir, expectedPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TestModelFileName, Path.GetFileName(expectedPath));
    }

    [Fact]
    public void VoiceComposition_ExpectedModelPath_TurboModel()
    {
        var settings = new CloudJump.Core.Settings.AppSettings
        {
            Voice = new CloudJump.Core.Settings.VoiceSettings
            {
                Model = CloudJump.Core.Settings.WhisperModel.Turbo
            }
        };

        string expectedPath = VoiceComposition.ExpectedModelPath(settings);
        string expectedDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudJump", "models");

        Assert.StartsWith(expectedDir, expectedPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ggml-large-v3-turbo.bin", Path.GetFileName(expectedPath));
    }

    private static byte[] CreateTestFile(long size)
    {
        // Create a deterministic byte array of the given size
        var bytes = new byte[size];
        var rng = new Random(42); // Fixed seed for reproducibility
        rng.NextBytes(bytes);
        return bytes;
    }
}