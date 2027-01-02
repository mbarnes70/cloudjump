using System.Security.Cryptography;
using System.Text;

namespace CloudJump.Voice;

/// <summary>
/// Downloads the whisper.cpp server ZIP from a pinned URL, verifies its SHA-256,
/// and extracts all files (whisper-server.exe + MinGW runtime DLLs) to the destination.
///
/// Mirrors the ModelDownloader pattern (progress reporting, SHA-256 verification,
/// cancellation support). Fail-closed security: never writes a file without first
/// verifying the ZIP's SHA-256 against the pinned catalog value.
/// </summary>
public sealed class WhisperServerDownloader : IDisposable
{
    private static readonly int CopyBufferSize = 1 << 16;
    private static readonly TimeSpan ProgressMinInterval = TimeSpan.FromMilliseconds(50);

    private readonly HttpClient _client;
    private readonly bool _ownsClient;

    /// <summary>Creates a downloader that owns its HttpClient (production use).</summary>
    public WhisperServerDownloader()
        : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, ownsClient: true)
    {
    }

    /// <summary>Creates a downloader over an injected client (tests: fake HTTP source).</summary>
    public WhisperServerDownloader(HttpClient client, bool ownsClient = false)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ownsClient = ownsClient;
    }

    /// <summary>Async-dispose sink so the type composes cleanly with DI containers.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Disposes the HTTP client if this instance owns it.</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    /// <summary>
    /// The four VC++ runtime DLLs that whisper-server.exe (MSVC build) imports.
    /// These are not included in the pinned whisper.cpp release ZIP but are staged
    /// app-local by the CloudJump installer (UT-E fix for 0xC0000135).
    /// </summary>
    private static readonly string[] VcRuntimeDlls =
    {
        "MSVCP140.dll",
        "VCRUNTIME140.dll",
        "VCRUNTIME140_1.dll",
        "VCOMP140.dll"
    };

    /// <summary>
    /// Downloads the server ZIP, verifies its SHA-256, extracts all files
    /// to <paramref name="destinationDirectory"/>, and returns the path to
    /// the extracted whisper-server.exe.
    ///
    /// Progress is reported through <paramref name="progress"/> and cancellation
    /// is honoured via <paramref name="cancellationToken"/>.
    /// </summary>
    /// <returns>The final path to the extracted whisper-server.exe.</returns>
    /// <exception cref="OperationCanceledException">When cancellation is requested.</exception>
    /// <exception cref="IOException">When SHA-256 verification fails or the ZIP is invalid.</exception>
    public async Task<string> DownloadAsync(
        WhisperServerInfo info,
        string destinationDirectory,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? bundleDirectory = null)
    {
        if (info is null)
            throw new ArgumentNullException(nameof(info));
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new ArgumentException("Destination directory cannot be null or empty.", nameof(destinationDirectory));

        Directory.CreateDirectory(destinationDirectory);

        string tempZipPath = Path.Combine(destinationDirectory, "server-download.zip.tmp");
        string finalExePath = Path.Combine(destinationDirectory, info.FileName);

        try
        {
            // 1. Download the ZIP
            await DownloadZipAsync(info.DownloadUrl, tempZipPath, progress, cancellationToken)
                .ConfigureAwait(false);

            // 2. Verify the ZIP's SHA-256 (fail-closed: never extract unverified data)
            await VerifyZipSha256Async(tempZipPath, info.Sha256, cancellationToken)
                .ConfigureAwait(false);

            // 3. Extract all files from the ZIP to the destination directory
            await ExtractZipAsync(tempZipPath, destinationDirectory, cancellationToken)
                .ConfigureAwait(false);

            // 3a. Seed VC++ runtime DLLs from the app's bundle directory (best-effort, non-fail-closed).
            // Only copies if the source has the DLL and the destination doesn't already have it
            // (never overwrites files that shipped in the ZIP). When no explicit bundle directory
            // is given, default to the installer-staged bundle next to the executable
            // (install-dir\whisper — where build-installer.ps1 places the runtime DLLs).
            var effectiveBundleDir = bundleDirectory ?? Path.Combine(AppContext.BaseDirectory, "whisper");
            SeedVcRuntimeDlls(effectiveBundleDir, destinationDirectory);

            // 3b. Write the per-file hash manifest AFTER seeding so the seeded VC++ runtime
            // DLLs are covered too: they are trusted bundle copies, and including them in the
            // manifest means IsServerPresentAndValid also detects tampering with them.
            WriteExtractionManifest(destinationDirectory);

            // 4. Verify the EXE was extracted
            if (!File.Exists(finalExePath))
            {
                throw new IOException(
                    $"Expected file '{info.FileName}' not found after extracting ZIP. " +
                    "The archive may be corrupt or have an unexpected layout.");
            }

            return finalExePath;
        }
        finally
        {
            // Always clean up the temp ZIP, even on failure
            if (File.Exists(tempZipPath))
            {
                try { File.Delete(tempZipPath); } catch { /* best-effort */ }
            }
        }
    }

    /// <summary>
    /// Convenience overload that uses the pinned catalog entry.
    /// </summary>
    public Task<string> DownloadAsync(
        string destinationDirectory,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? bundleDirectory = null)
    {
        return DownloadAsync(WhisperServerCatalog.Server, destinationDirectory, progress, cancellationToken, bundleDirectory);
    }

    /// <summary>
    /// Downloads the ZIP file with progress reporting.
    /// </summary>
    private async Task DownloadZipAsync(
        string url,
        string tempPath,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await _client.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long? total = response.Content.Headers.ContentLength;

        await using (var target = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true))
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            var buffer = new byte[CopyBufferSize];
            long received = 0;
            var lastReport = Environment.TickCount64;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                Report(progress, received, total, ref lastReport);
            }

            Report(progress, received, total, ref lastReport, force: true);
            if (total is { } expected && received != expected)
            {
                throw new IOException($"Download truncated: expected {expected} bytes, received {received}.");
            }
        }
    }

    /// <summary>
    /// Verifies the SHA-256 of the downloaded ZIP against the expected value.
    /// </summary>
    private static Task VerifyZipSha256Async(
        string zipPath,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        using var stream = File.OpenRead(zipPath);
        SHA256.HashData(stream, hash);
        string actual = WhisperServerCatalog.ToHex(hash);
        string expected = expectedSha256.ToLowerInvariant();

        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            File.Delete(zipPath); // Never leave an unverified file on disk
            throw new IOException(
                $"SHA-256 mismatch for server ZIP: expected {expected}, got {actual}. " +
                "The download was deleted.");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Extracts all files from the ZIP to the destination directory.
    /// The official whisper-bin-x64.zip places everything under a leading
    /// "Release/" directory; that single leading segment is stripped so the
    /// server EXE and its DLLs land directly in the destination directory.
    /// Archives without the prefix are extracted as-is. Entries that attempt
    /// path traversal are rejected (fail-closed).
    /// </summary>
    private static Task ExtractZipAsync(
        string zipPath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        const string ReleasePrefix = "Release/";

        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip directory entries (Name is empty for them).
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            string relative = entry.FullName.Replace('\\', '/');
            if (relative.StartsWith(ReleasePrefix, StringComparison.OrdinalIgnoreCase))
                relative = relative.Substring(ReleasePrefix.Length);
            if (relative.Length == 0)
                continue;

            string targetPath = Path.Combine(destinationDirectory, relative);

            // Zip-slip hardening: resolve the target to its full path and require it to
            // stay inside the destination directory. Path.Combine returns the second
            // argument unchanged when it is rooted (e.g. "C:/evil.exe"), so absolute
            // entries and ".." traversal both fail the containment check below.
            string fullDestination = Path.GetFullPath(destinationDirectory);
            if (!fullDestination.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullDestination += Path.DirectorySeparatorChar;
            string fullTarget = Path.GetFullPath(targetPath);
            if (Path.IsPathRooted(relative) ||
                !fullTarget.StartsWith(fullDestination, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"ZIP entry '{entry.FullName}' attempts a path traversal; refusing to extract.");
            }

            string? targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            using var source = entry.Open();
            using var target = File.Create(targetPath);
            source.CopyTo(target);
        }

        return Task.CompletedTask;
    }

    private static void Report(
        IProgress<DownloadProgress>? progress,
        long received,
        long? total,
        ref long lastReportTicks,
        bool force = false)
    {
        if (progress is null)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (!force && now - lastReportTicks < ProgressMinInterval.TotalMilliseconds)
        {
            return;
        }

        lastReportTicks = now;
        double? fraction = total is { } t && t > 0 ? (double)received / t : null;
        progress.Report(new DownloadProgress(received, total, fraction));
    }

    /// <summary>
    /// Name of the per-file hash manifest written next to the extracted binaries.
    /// Maps relative file paths (forward-slash separated) to lowercase SHA-256 hex.
    /// </summary>
    public const string ExtractionManifestFileName = "extraction-manifest.json";

    /// <summary>
    /// Writes <see cref="ExtractionManifestFileName"/> into <paramref name="destinationDirectory"/>,
    /// covering every file currently in that directory tree (relative path -> lowercase SHA-256).
    /// The manifest itself and any leftover download temp file are excluded.
    /// Call AFTER seeding so bundle-staged VC++ runtime DLLs are covered by the manifest too.
    /// </summary>
    private static void WriteExtractionManifest(string destinationDirectory)
    {
        string manifestPath = Path.Combine(destinationDirectory, ExtractionManifestFileName);
        var manifest = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (string file in Directory.EnumerateFiles(destinationDirectory, "*", SearchOption.AllDirectories))
        {
            string fullPath = Path.GetFullPath(file);
            if (string.Equals(fullPath, Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase))
                continue; // the manifest never hashes itself
            if (file.EndsWith(".zip.tmp", StringComparison.OrdinalIgnoreCase))
                continue; // leftover download temp (should not exist, but never trust it)

            string relative = Path.GetRelativePath(destinationDirectory, fullPath).Replace('\\', '/');
            manifest[relative] = ComputeFileSha256Hex(fullPath);
        }

        string json = System.Text.Json.JsonSerializer.Serialize(
            manifest,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

        // Atomic-ish write: temp file then replace, so a crash mid-write never leaves
        // a truncated manifest that would look like a "missing entry" later.
        string tempManifest = manifestPath + ".tmp";
        File.WriteAllText(tempManifest, json);
        File.Move(tempManifest, manifestPath, overwrite: true);
    }

    /// <summary>
    /// Computes the lowercase hex SHA-256 of a file on disk.
    /// </summary>
    private static string ComputeFileSha256Hex(string filePath)
    {
        using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, useAsync: false);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(stream, hash);
        return WhisperServerCatalog.ToHex(hash);
    }

    /// <summary>
    /// True when the server install in <paramref name="destinationDirectory"/> is verified:
    /// the EXE exists AND the extraction manifest exists AND every manifest entry re-hashes
    /// to its recorded SHA-256. A missing manifest (e.g. pre-manifest 0.2.x installs) is
    /// treated as UNVERIFIED and returns false so the caller re-downloads/re-extracts —
    /// that is intentional: the whole point is to detect tampering in the user-writable
    /// extraction directory.
    /// </summary>
    public static bool IsServerPresentAndValid(string destinationDirectory)
    {
        string path = Path.Combine(destinationDirectory, WhisperServerCatalog.ExpectedExeName);
        if (!File.Exists(path))
        {
            return false;
        }

        string manifestPath = Path.Combine(destinationDirectory, ExtractionManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return false; // no manifest = unverified install
        }

        try
        {
            var manifest = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(manifestPath));
            if (manifest is null || manifest.Count == 0)
                return false;

            // The EXE itself must be covered by the manifest.
            if (!manifest.ContainsKey(WhisperServerCatalog.ExpectedExeName))
                return false;

            string fullDestination = Path.GetFullPath(destinationDirectory);
            if (!fullDestination.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullDestination += Path.DirectorySeparatorChar;

            foreach (var (relative, expected) in manifest)
            {
                string targetPath = Path.Combine(destinationDirectory, relative);
                string fullTarget = Path.GetFullPath(targetPath);

                // A tampered manifest must not be able to point us at arbitrary files.
                if (Path.IsPathRooted(relative) ||
                    !fullTarget.StartsWith(fullDestination, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (!File.Exists(fullTarget))
                    return false; // manifest entry missing on disk

                string actual = ComputeFileSha256Hex(fullTarget);
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                    return false; // hash mismatch — tampered or corrupt
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or System.Text.Json.JsonException)
        {
            // Unreadable/corrupt manifest or file = unverified.
            return false;
        }
    }

    /// <summary>
    /// Best-effort seeding of VC++ runtime DLLs from the app's bundle directory
    /// (the install-dir whisper folder next to the executable) into the extraction
    /// directory. Only copies a DLL if:
    /// 1. The bundle directory exists and contains the DLL
    /// 2. The extraction directory does NOT already have that DLL (never overwrites
    ///    files that shipped in the downloaded ZIP)
    /// Missing source DLLs are silently skipped — the download path must not
    /// become fail-closed.
    ///
    /// Manifest note: in the DownloadAsync flow this runs BEFORE WriteExtractionManifest,
    /// so any DLLs seeded here are included in the extraction manifest and are therefore
    /// tamper-checked by IsServerPresentAndValid like every other extracted file. (They
    /// are trusted installer/bundle copies, but including them costs nothing and closes
    /// the same tampering hole.)
    /// </summary>
    /// <param name="bundleDirectory">The app's bundle directory (e.g. AppContext.BaseDirectory + "\\whisper"). Can be null.</param>
    /// <param name="destinationDirectory">The extraction directory where the ZIP was unpacked.</param>
    public static void SeedVcRuntimeDlls(string? bundleDirectory, string destinationDirectory)
    {
        if (string.IsNullOrEmpty(bundleDirectory) || !Directory.Exists(bundleDirectory))
            return;

        try
        {
            foreach (string dll in VcRuntimeDlls)
            {
                string srcPath = Path.Combine(bundleDirectory, dll);
                string dstPath = Path.Combine(destinationDirectory, dll);

                // Only copy if source exists AND destination does NOT exist (never overwrite ZIP files)
                if (File.Exists(srcPath) && !File.Exists(dstPath))
                {
                    File.Copy(srcPath, dstPath);
                }
            }
        }
        catch
        {
            // Best-effort: any failure (permissions, locked files, etc.) is silently ignored.
            // The download path must not become fail-closed.
        }
    }
}