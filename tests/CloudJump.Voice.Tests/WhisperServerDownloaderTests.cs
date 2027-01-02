using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace CloudJump.Voice.Tests;

public class WhisperServerDownloaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudjump-voice-server-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { }
    }

    private static byte[] CreateZipWithExe(byte[] exePayload)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("whisper-server.exe");
            using (var es = entry.Open())
            {
                es.Write(exePayload);
            }
            // Also add a DLL (mimics the real ZIP layout)
            var dllEntry = zip.CreateEntry("libgcc_s_seh-1.dll");
            using (var dllEs = dllEntry.Open())
            {
                dllEs.Write(new byte[] { 0x4D, 0x5A }); // "MZ" signature
            }
        }
        return ms.ToArray();
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        var sb = new System.Text.StringBuilder(hash.Length * 2);
        foreach (byte b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    // --- IsServerPresentAndValid tests ---

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenDirMissing()
    {
        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenFileMissing()
    {
        Directory.CreateDirectory(_dir);
        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    /// <summary>
    /// Writes a valid extraction manifest for every file currently in <paramref name="dir"/>
    /// (mirrors what WriteExtractionManifest produces after a real DownloadAsync).
    /// </summary>
    private static void WriteManifestForDir(string dir)
    {
        var manifest = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(dir, file).Replace('\\', '/');
            byte[] data = File.ReadAllBytes(file);
            manifest[relative] = WhisperServerCatalog.HashHex(data);
        }
        string json = System.Text.Json.JsonSerializer.Serialize(manifest);
        File.WriteAllText(Path.Combine(dir, WhisperServerDownloader.ExtractionManifestFileName), json);
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsTrue_WhenExePresentWithValidManifest()
    {
        Directory.CreateDirectory(_dir);
        string exePath = Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName);
        File.WriteAllBytes(exePath, new byte[] { 1, 2, 3 });
        WriteManifestForDir(_dir);

        Assert.True(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public async Task IsServerPresentAndValid_ReturnsTrue_AfterFullDownload()
    {
        // End-to-end: a successful DownloadAsync must leave an install that
        // IsServerPresentAndValid accepts.
        byte[] exePayload = new byte[128];
        Random.Shared.NextBytes(exePayload);
        byte[] zipData = CreateZipWithExe(exePayload);
        var testInfo = WhisperServerCatalog.Server with { Sha256 = ComputeSha256Hex(zipData), DownloadUrl = "placeholder://replaced" };
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };
        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        await downloader.DownloadAsync(testInfo, _dir);

        Assert.True(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenExePresentButManifestMissing()
    {
        // CJ-P2-14: legacy 0.2.x installs (exe present, no manifest) must be treated
        // as UNVERIFIED so the caller re-downloads/re-extracts.
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName), new byte[] { 1, 2, 3 });

        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenExeTampered()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName), new byte[] { 1, 2, 3 });
        WriteManifestForDir(_dir);

        // Tamper AFTER the manifest was written.
        File.WriteAllBytes(Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName), new byte[] { 9, 9, 9, 9 });

        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenManifestEntryFileMissing()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(_dir, "libgcc_s_seh-1.dll"), new byte[] { 0x4D, 0x5A });
        WriteManifestForDir(_dir);

        File.Delete(Path.Combine(_dir, "libgcc_s_seh-1.dll"));

        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenManifestCorrupt()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(_dir, WhisperServerDownloader.ExtractionManifestFileName), "{ not json !!!");

        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenManifestHasTraversalEntry()
    {
        // A tampered manifest must not be able to vouch for files outside the directory.
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName), new byte[] { 1, 2, 3 });
        string outsideFile = Path.Combine(Path.GetTempPath(), $"cloudjump-traversal-{Guid.NewGuid():N}.txt");
        File.WriteAllBytes(outsideFile, new byte[] { 0xEE });
        try
        {
            string relativeOutside = Path.GetRelativePath(_dir, outsideFile).Replace('\\', '/');
            string manifestJson = System.Text.Json.JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    [WhisperServerCatalog.ExpectedExeName] = WhisperServerCatalog.HashHex(new byte[] { 1, 2, 3 }),
                    [relativeOutside] = WhisperServerCatalog.HashHex(new byte[] { 0xEE })
                });
            File.WriteAllText(Path.Combine(_dir, WhisperServerDownloader.ExtractionManifestFileName), manifestJson);

            Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
        }
        finally
        {
            try { File.Delete(outsideFile); } catch { }
        }
    }

    [Fact]
    public async Task Download_WritesManifest_CoveringAllExtractedFiles()
    {
        byte[] exePayload = new byte[64];
        Random.Shared.NextBytes(exePayload);
        byte[] zipData = CreateZipWithExe(exePayload);
        var testInfo = WhisperServerCatalog.Server with { Sha256 = ComputeSha256Hex(zipData), DownloadUrl = "placeholder://replaced" };
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };
        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        await downloader.DownloadAsync(testInfo, _dir);

        string manifestPath = Path.Combine(_dir, WhisperServerDownloader.ExtractionManifestFileName);
        Assert.True(File.Exists(manifestPath));
        var manifest = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(manifestPath));
        Assert.NotNull(manifest);
        Assert.Equal(2, manifest!.Count);
        Assert.Equal(WhisperServerCatalog.HashHex(exePayload), manifest["whisper-server.exe"]);
        // Hashes must be lowercase hex.
        Assert.Matches(new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}$"), manifest["whisper-server.exe"]);
        Assert.Matches(new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}$"), manifest["libgcc_s_seh-1.dll"]);
    }

    [Fact]
    public async Task Download_IncludesSeededRuntimeDlls_InManifest()
    {
        // Seeded VC++ runtime DLLs (trusted bundle copies) must be covered by the manifest.
        byte[] exePayload = new byte[64];
        Random.Shared.NextBytes(exePayload);
        byte[] zipData = CreateZipWithExe(exePayload);
        var testInfo = WhisperServerCatalog.Server with { Sha256 = ComputeSha256Hex(zipData), DownloadUrl = "placeholder://replaced" };
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };
        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        using var bundle = new TempDir();
        byte[] dllBytes = { 0x4D, 0x5A, 0x01 };
        File.WriteAllBytes(Path.Combine(bundle.Path, "MSVCP140.dll"), dllBytes);

        await downloader.DownloadAsync(testInfo, _dir, bundleDirectory: bundle.Path);

        var manifest = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(_dir, WhisperServerDownloader.ExtractionManifestFileName)));
        Assert.NotNull(manifest);
        Assert.True(manifest!.ContainsKey("MSVCP140.dll"));
        Assert.Equal(WhisperServerCatalog.HashHex(dllBytes), manifest["MSVCP140.dll"]);
        Assert.True(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    // --- Zip-slip hardening tests (CJ-P2-14) ---

    private static byte[] CreateZipWithMaliciousEntry(string entryFullName)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var exeEntry = zip.CreateEntry(WhisperServerCatalog.ExpectedExeName);
            using (var es = exeEntry.Open()) es.Write(new byte[] { 1, 2, 3 });
            var evilEntry = zip.CreateEntry(entryFullName);
            using (var vs = evilEntry.Open()) vs.Write(new byte[] { 0xDE, 0xAD });
        }
        return ms.ToArray();
    }

    private static async Task RunDownloadAsync(string dir, byte[] zipData)
    {
        var testInfo = WhisperServerCatalog.Server with
        {
            Sha256 = ComputeSha256Hex(zipData),
            DownloadUrl = "placeholder://replaced"
        };
        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };
        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);
        await downloader.DownloadAsync(testInfo, dir);
    }

    [Fact]
    public async Task Download_RelativeTraversalEntry_Throws_AndWritesNothingOutside()
    {
        byte[] zipData = CreateZipWithMaliciousEntry(@"..\evil.exe");
        string outsideTarget = Path.GetFullPath(Path.Combine(_dir, "..", "evil.exe"));

        await Assert.ThrowsAsync<IOException>(() => RunDownloadAsync(_dir, zipData));

        Assert.False(File.Exists(outsideTarget));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.exe")));
    }

    [Fact]
    public async Task Download_AbsolutePathEntry_Throws_AndWritesNothingOutside()
    {
        byte[] zipData = CreateZipWithMaliciousEntry("C:/evil.exe");
        // entry name after prefix-strip is rooted → must be rejected outright
        await Assert.ThrowsAsync<IOException>(() => RunDownloadAsync(_dir, zipData));

        Assert.False(File.Exists(@"C:\evil.exe"));
    }

    [Fact]
    public async Task Download_NestedTraversalEntry_Throws()
    {
        byte[] zipData = CreateZipWithMaliciousEntry(@"sub/../../evil.exe");
        await Assert.ThrowsAsync<IOException>(() => RunDownloadAsync(_dir, zipData));
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(_dir, "..", "evil.exe"))));
    }

    [Fact]
    public void IsServerPresentAndValid_ReturnsFalse_WhenExeIsEmpty()
    {
        Directory.CreateDirectory(_dir);
        string exePath = Path.Combine(_dir, WhisperServerCatalog.ExpectedExeName);
        File.WriteAllBytes(exePath, Array.Empty<byte>());

        Assert.False(WhisperServerDownloader.IsServerPresentAndValid(_dir));
    }

    // --- HashHex tests ---

    [Fact]
    public void HashHex_MatchesSha256Computation()
    {
        byte[] data = new byte[] { 0x00, 0x01, 0x02, 0x03 };
        string expected = ComputeSha256Hex(data);
        string actual = WhisperServerCatalog.HashHex(data);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void HashHex_EmptyInput()
    {
        byte[] data = Array.Empty<byte>();
        string expected = ComputeSha256Hex(data);
        string actual = WhisperServerCatalog.HashHex(data);

        Assert.Equal(expected, actual);
    }

    // --- Catalog tests ---

    [Fact]
    public void Catalog_HasExpectedValues()
    {
        // SHA-256 hash should be 64 lowercase hex chars
        Assert.Equal(64, WhisperServerCatalog.ServerSha256.Length);
        Assert.Matches(new System.Text.RegularExpressions.Regex("^[0-9a-f]+$"), WhisperServerCatalog.ServerSha256);

        // Download URL should be HTTPS
        Assert.StartsWith("https://", WhisperServerCatalog.ServerDownloadUrl);

        // Expected EXE name
        Assert.Equal("whisper-server.exe", WhisperServerCatalog.ExpectedExeName);
    }

    [Fact]
    public void Catalog_ServerInfo_HasConsistentFields()
    {
        var info = WhisperServerCatalog.Server;

        Assert.Equal(WhisperServerCatalog.ExpectedExeName, info.FileName);
        Assert.Equal(WhisperServerCatalog.ServerSha256, info.Sha256);
        Assert.Equal(WhisperServerCatalog.ServerDownloadUrl, info.DownloadUrl);
        Assert.True(info.SizeBytes > 0);
    }

    // --- Download tests (using FakeHttpServer) ---

    [Fact]
    public async Task Download_WritesVerifiedExe_AfterChecksumPass()
    {
        byte[] exePayload = new byte[256];
        Random.Shared.NextBytes(exePayload);
        byte[] zipData = CreateZipWithExe(exePayload);
        string expectedSha256 = ComputeSha256Hex(zipData);

        // Build a test info with the correct hash for our fake ZIP
        var testInfo = WhisperServerCatalog.Server with
        {
            Sha256 = expectedSha256,
            DownloadUrl = "placeholder://replaced"
        };

        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };

        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        string path = await downloader.DownloadAsync(testInfo, _dir);

        Assert.Equal(Path.Combine(_dir, "whisper-server.exe"), path);
        Assert.True(File.Exists(path));
        // The EXE should be present with the expected content
        byte[] written = await File.ReadAllBytesAsync(path);
        Assert.Equal(exePayload, written);
        // The DLL should also be extracted
        Assert.True(File.Exists(Path.Combine(_dir, "libgcc_s_seh-1.dll")));
        // The temp ZIP should be cleaned up
        Assert.False(File.Exists(Path.Combine(_dir, "server-download.zip.tmp")));
    }

    [Fact]
    public async Task Download_ReleasePrefixedZip_ExtractsToDestinationRoot()
    {
        // Regression: the real whisper-bin-x64.zip (build b5907) places every
        // file under a leading "Release/" directory. The downloader must strip
        // that prefix so whisper-server.exe lands at the destination root.
        byte[] exePayload = new byte[128];
        Random.Shared.NextBytes(exePayload);

        byte[] zipData;
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var exeEntry = zip.CreateEntry("Release/whisper-server.exe");
                using (var es = exeEntry.Open())
                {
                    es.Write(exePayload);
                }
                var dllEntry = zip.CreateEntry("Release/whisper.dll");
                using (var ds = dllEntry.Open())
                {
                    ds.Write(new byte[] { 0x4D, 0x5A }); // "MZ" signature
                }
            }
            zipData = ms.ToArray();
        }

        string expectedSha256 = ComputeSha256Hex(zipData);
        var testInfo = WhisperServerCatalog.Server with
        {
            Sha256 = expectedSha256,
            DownloadUrl = "placeholder://replaced"
        };

        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };

        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        string path = await downloader.DownloadAsync(testInfo, _dir);

        Assert.Equal(Path.Combine(_dir, "whisper-server.exe"), path);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(_dir, "whisper.dll")));
        // No leftover "Release" subdirectory — prefix was stripped, not nested.
        Assert.False(Directory.Exists(Path.Combine(_dir, "Release")));
    }

    [Fact]
    public async Task Download_ReportsProgress_AndCompletes()
    {
        byte[] exePayload = new byte[512];
        Random.Shared.NextBytes(exePayload);
        byte[] zipData = CreateZipWithExe(exePayload);
        string expectedSha256 = ComputeSha256Hex(zipData);

        var testInfo = WhisperServerCatalog.Server with
        {
            Sha256 = expectedSha256,
            DownloadUrl = "placeholder://replaced"
        };

        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };

        var reports = new List<DownloadProgress>();
        var progress = new Progress<DownloadProgress>(reports.Add);

        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        await downloader.DownloadAsync(testInfo, _dir, progress);

        Assert.NotEmpty(reports);
        Assert.Equal(zipData.Length, reports[^1].BytesReceived);
        Assert.Equal(zipData.Length, reports[^1].TotalBytes);
        Assert.Equal(1.0, reports[^1].Fraction!.Value, precision: 5);
    }

    [Fact]
    public async Task Download_ChecksumMismatch_Throws_AndDeletesZip()
    {
        byte[] exePayload = new byte[] { 1, 2, 3 };
        byte[] zipData = CreateZipWithExe(exePayload);

        // Use a wrong hash to force a mismatch
        var testInfo = WhisperServerCatalog.Server with
        {
            Sha256 = new string('0', 64),
            DownloadUrl = "placeholder://replaced"
        };

        using var server = new FakeHttpServer((ctx, ct) => FakeHttpServer.ServeBytesAsync(ctx, zipData, ct));
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };

        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        await Assert.ThrowsAsync<IOException>(
            () => downloader.DownloadAsync(testInfo, _dir));

        // No EXE should have been written
        Assert.False(File.Exists(Path.Combine(_dir, "whisper-server.exe")));
        // The temp ZIP should have been deleted
        Assert.False(File.Exists(Path.Combine(_dir, "server-download.zip.tmp")));
    }

    [Fact]
    public async Task Download_Cancelled_CleansUpTempFiles()
    {
        byte[] exePayload = new byte[1_000_000];
        Random.Shared.NextBytes(exePayload);
        byte[] zipData = CreateZipWithExe(exePayload);
        string expectedSha256 = ComputeSha256Hex(zipData);

        var testInfo = WhisperServerCatalog.Server with
        {
            Sha256 = expectedSha256,
            DownloadUrl = "placeholder://replaced"
        };

        using var server = new FakeHttpServer(async (ctx, ct) =>
        {
            // Trickle slowly so the cancel lands mid-download
            ctx.Response.ContentLength64 = zipData.Length;
            foreach (var chunk in zipData.Chunk(10_000))
            {
                ct.ThrowIfCancellationRequested();
                await ctx.Response.OutputStream.WriteAsync(chunk, ct);
                await Task.Delay(20, ct);
            }
            ctx.Response.Close();
        });
        testInfo = testInfo with { DownloadUrl = new Uri(server.BaseAddress, "server.zip").ToString() };

        using var cts = new CancellationTokenSource(150);
        using var http = new HttpClient();
        using var downloader = new WhisperServerDownloader(http, ownsClient: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => downloader.DownloadAsync(testInfo, _dir, cancellationToken: cts.Token));

        // The temp ZIP is removed; nothing masquerades as a downloaded server
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Catalog_HashHex_IsLowerCase()
    {
        byte[] data = new byte[32];
        Random.Shared.NextBytes(data);
        string hash = WhisperServerCatalog.HashHex(data);
        Assert.Equal(hash.ToLowerInvariant(), hash);
    }

    [Fact]
    public void Catalog_ToxHex_MatchesManualSha256()
    {
        byte[] data = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        string manual = ComputeSha256Hex(data);
        string catalog = WhisperServerCatalog.HashHex(data);
        Assert.Equal(manual, catalog);
    }

    // ── UT-E: SeedVcRuntimeDlls tests ──────────────────────────────────────

    [Fact]
    public void SeedVcRuntimeDlls_NullBundleDir_DoesNothing()
    {
        using var temp = new TempDir();
        WhisperServerDownloader.SeedVcRuntimeDlls(null, temp.Path);
        WhisperServerDownloader.SeedVcRuntimeDlls("", temp.Path);

        // No exception, no files created
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void SeedVcRuntimeDlls_NonExistentBundleDir_DoesNothing()
    {
        using var temp = new TempDir();
        string missingDir = Path.Combine(temp.Path, "missing");
        WhisperServerDownloader.SeedVcRuntimeDlls(missingDir, temp.Path);

        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void SeedVcRuntimeDlls_CopiesMissingDlls_WhenSourceHasThem()
    {
        using var src = new TempDir();
        using var dst = new TempDir();

        // Create two of the four DLLs in the source
        File.WriteAllBytes(Path.Combine(src.Path, "MSVCP140.dll"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(src.Path, "VCRUNTIME140.dll"), [0x4D, 0x5A]);

        WhisperServerDownloader.SeedVcRuntimeDlls(src.Path, dst.Path);

        // Only the two present in source should be copied
        Assert.True(File.Exists(Path.Combine(dst.Path, "MSVCP140.dll")));
        Assert.True(File.Exists(Path.Combine(dst.Path, "VCRUNTIME140.dll")));
        Assert.False(File.Exists(Path.Combine(dst.Path, "VCRUNTIME140_1.dll")));
        Assert.False(File.Exists(Path.Combine(dst.Path, "VCOMP140.dll")));
    }

    [Fact]
    public void SeedVcRuntimeDlls_DoesNotOverwrite_ExistingDllInDestination()
    {
        using var src = new TempDir();
        using var dst = new TempDir();

        // Source has the DLL
        File.WriteAllBytes(Path.Combine(src.Path, "MSVCP140.dll"), [0x4D, 0x5A, 0x01]); // source version
        // Destination already has a different version (simulating ZIP-provided DLL)
        File.WriteAllBytes(Path.Combine(dst.Path, "MSVCP140.dll"), [0x4D, 0x5A, 0x02]); // ZIP version

        WhisperServerDownloader.SeedVcRuntimeDlls(src.Path, dst.Path);

        // Destination should keep the ZIP version (not overwritten)
        byte[] dstContent = File.ReadAllBytes(Path.Combine(dst.Path, "MSVCP140.dll"));
        Assert.Equal([0x4D, 0x5A, 0x02], dstContent);
    }

    [Fact]
    public void SeedVcRuntimeDlls_AllFourDlls_CopiedWhenPresent()
    {
        using var src = new TempDir();
        using var dst = new TempDir();

        // Create all four DLLs in the source
        foreach (string dll in new[] { "MSVCP140.dll", "VCRUNTIME140.dll", "VCRUNTIME140_1.dll", "VCOMP140.dll" })
        {
            File.WriteAllBytes(Path.Combine(src.Path, dll), [0x4D, 0x5A]);
        }

        WhisperServerDownloader.SeedVcRuntimeDlls(src.Path, dst.Path);

        // All four should be copied
        Assert.True(File.Exists(Path.Combine(dst.Path, "MSVCP140.dll")));
        Assert.True(File.Exists(Path.Combine(dst.Path, "VCRUNTIME140.dll")));
        Assert.True(File.Exists(Path.Combine(dst.Path, "VCRUNTIME140_1.dll")));
        Assert.True(File.Exists(Path.Combine(dst.Path, "VCOMP140.dll")));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cloudjump-seed-test", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}