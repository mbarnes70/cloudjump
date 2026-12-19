namespace CloudJump.Voice.Tests;

public class ModelDownloaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudjump-voice-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { }
    }

    private static WhisperModelInfo MakeModel(byte[] payload) => new(
        key: "test",
        displayName: "Test model",
        sizeBytes: payload.Length,
        downloadUrl: "placeholder://replaced-per-test",
        sha256: WhisperModelCatalog.HashHex(payload),
        isDefault: false);

    [Fact]
    public async Task Download_WritesVerifiedFile_AfterChecksumPass()
    {
        byte[] payload = new byte[1024];
        Random.Shared.NextBytes(payload);
        var model = MakeModel(payload);
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, payload, ct));

        using var http = new HttpClient();
        var url = new Uri(server.BaseAddress, "model.bin").ToString();
        var testModel = model with { DownloadUrl = url };
        using var downloader = new ModelDownloader(http, ownsClient: false);

        string path = await downloader.DownloadAsync(testModel, _dir);

        Assert.Equal(Path.Combine(_dir, "model.bin"), path);
        Assert.True(File.Exists(path));
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(path + ".part"));
    }

    [Fact]
    public async Task Download_ReportsProgress_AndCompletes()
    {
        byte[] payload = new byte[512];
        Random.Shared.NextBytes(payload);
        var model = MakeModel(payload) with { DownloadUrl = "will-be-set" };
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, payload, ct));
        model = model with { DownloadUrl = new Uri(server.BaseAddress, "model.bin").ToString() };

        var reports = new List<DownloadProgress>();
        var progress = new Progress<DownloadProgress>(reports.Add);
        using var downloader = new ModelDownloader(new HttpClient(), ownsClient: false);

        await downloader.DownloadAsync(model, _dir, progress);

        Assert.NotEmpty(reports);
        Assert.Equal(payload.Length, reports[^1].BytesReceived);
        Assert.Equal(payload.Length, reports[^1].TotalBytes);
        Assert.Equal(1.0, reports[^1].Fraction!.Value, precision: 5);
    }

    [Fact]
    public async Task Download_ChecksumMismatch_Throws_AndDeletesFile()
    {
        byte[] payload = new byte[] { 1, 2, 3, 4, 5 };
        var model = MakeModel(payload) with { Sha256 = new string('0', 64) };
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, payload, ct));
        model = model with { DownloadUrl = new Uri(server.BaseAddress, "model.bin").ToString() };

        using var downloader = new ModelDownloader(new HttpClient(), ownsClient: false);

        var ex = await Assert.ThrowsAsync<ModelChecksumMismatchException>(
            () => downloader.DownloadAsync(model, _dir));

        Assert.Equal(new string('0', 64), ex.ExpectedSha256);
        Assert.Equal(WhisperModelCatalog.HashHex(payload), ex.ActualSha256);
        Assert.Empty(Directory.GetFiles(_dir)); // temp .part file is gone too
    }

    [Fact]
    public async Task Download_Cancelled_DeletesTempFile()
    {
        byte[] payload = new byte[1_000_000];
        Random.Shared.NextBytes(payload);
        var model = MakeModel(payload);
        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            // Trickle slowly so the cancel lands mid-download.
            ctx.Response.ContentLength64 = payload.Length;
            foreach (var chunk in payload.Chunk(10_000))
            {
                ct.ThrowIfCancellationRequested();
                await ctx.Response.OutputStream.WriteAsync(chunk, ct);
                await Task.Delay(20, ct);
            }

            ctx.Response.Close();
        });
        model = model with { DownloadUrl = new Uri(server.BaseAddress, "model.bin").ToString() };

        using var cts = new CancellationTokenSource(150);
        using var downloader = new ModelDownloader(new HttpClient(), ownsClient: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => downloader.DownloadAsync(model, _dir, cancellationToken: cts.Token));

        // The temp file is removed; nothing masquerades as a downloaded model.
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void IsModelPresentAndValid_ChecksSizeAndHash()
    {
        byte[] payload = new byte[] { 9, 8, 7 };
        var model = MakeModel(payload);
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, model.FileName);
        File.WriteAllBytes(path, payload);

        Assert.True(ModelDownloader.IsModelPresentAndValid(model, _dir));

        File.WriteAllBytes(path, new byte[] { 9, 8 });
        Assert.False(ModelDownloader.IsModelPresentAndValid(model, _dir));
    }
}
