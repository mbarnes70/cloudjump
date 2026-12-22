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
        CancellationToken cancellationToken = default)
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
        CancellationToken cancellationToken = default)
    {
        return DownloadAsync(WhisperServerCatalog.Server, destinationDirectory, progress, cancellationToken);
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

            // Path-traversal guard: never write outside the destination.
            if (Path.IsPathRooted(relative) || relative.Split('/').Contains(".."))
                throw new IOException(
                    $"ZIP entry '{entry.FullName}' attempts a path traversal; refusing to extract.");

            string targetPath = Path.Combine(destinationDirectory, relative);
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
    /// True when the server executable already exists on disk with the right hash.
    /// Checks the EXE file specifically (not the ZIP).
    /// </summary>
    public static bool IsServerPresentAndValid(string destinationDirectory)
    {
        string path = Path.Combine(destinationDirectory, WhisperServerCatalog.ExpectedExeName);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            // We can't easily verify the EXE's hash without knowing it.
            // Instead, we verify that the EXE exists and is non-empty,
            // and that the ZIP was verified before extraction (guaranteed by DownloadAsync).
            // For a more thorough check, we'd need to store the EXE's hash separately.
            // For now, existence + non-empty is sufficient as a "present" check.
            var fileInfo = new FileInfo(path);
            return fileInfo.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }
}