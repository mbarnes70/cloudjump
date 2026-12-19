using System.Security.Cryptography;

namespace CloudJump.Voice;

/// <summary>Snapshot of download progress, suitable for UI progress bars.</summary>
public sealed record DownloadProgress(long BytesReceived, long? TotalBytes, double? Fraction)
{
    /// <summary>Progress with no size information yet.</summary>
    public static readonly DownloadProgress Indeterminate = new(0, null, null);
}

/// <summary>Thrown when a downloaded model fails SHA-256 verification.</summary>
public sealed class ModelChecksumMismatchException : IOException
{
    public ModelChecksumMismatchException(string filePath, string expected, string actual)
        : base($"SHA-256 mismatch for '{filePath}': expected {expected}, got {actual}. The file was deleted.")
    {
        ExpectedSha256 = expected;
        ActualSha256 = actual;
    }

    public string ExpectedSha256 { get; }

    public string ActualSha256 { get; }
}

/// <summary>
/// Downloads a whisper.cpp model from a pinned URL and verifies its SHA-256
/// after download (DESIGN.md §6.5, Freefall's distribution pattern). The file
/// is streamed to a <c>.part</c> temp file in the destination directory and
/// moved to its final name only after verification passes — a failed or
/// cancelled download never leaves a half-written model behind.
///
/// The HTTP client is injected so tests can point at a fake local source; no
/// unit test downloads from the real internet.
/// </summary>
public sealed class ModelDownloader : IDisposable
{
    private static readonly int CopyBufferSize = 1 << 16;
    private static readonly TimeSpan ProgressMinInterval = TimeSpan.FromMilliseconds(50);

    private readonly HttpClient _client;
    private readonly bool _ownsClient;

    /// <summary>Creates a downloader that owns its HttpClient (production use).</summary>
    public ModelDownloader()
        : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, ownsClient: true)
    {
    }

    /// <summary>Creates a downloader over an injected client (tests: fake HTTP source).</summary>
    public ModelDownloader(HttpClient client, bool ownsClient = false)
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
    /// Downloads <paramref name="model"/> into <paramref name="destinationDirectory"/>
    /// and returns the final file path. Reports coarse progress through
    /// <paramref name="progress"/> and honours <paramref name="cancellationToken"/>
    /// (a cancelled download deletes its temp file).
    /// </summary>
    public async Task<string> DownloadAsync(
        WhisperModelInfo model,
        string destinationDirectory,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        Directory.CreateDirectory(destinationDirectory);
        string finalPath = Path.Combine(destinationDirectory, model.FileName);
        string tempPath = finalPath + ".part";

        try
        {
            using var response = await _client.GetAsync(
                model.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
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
                var lastReport = StopwatchStart();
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
                    throw new IOException(
                        $"Download truncated for '{model.FileName}': expected {expected} bytes, received {received}.");
                }
            }

            VerifyChecksum(tempPath, model);
            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>True when the model file already exists on disk with the right size and hash.</summary>
    public static bool IsModelPresentAndValid(WhisperModelInfo model, string destinationDirectory)
    {
        string path = Path.Combine(destinationDirectory, model.FileName);
        if (!File.Exists(path) || new FileInfo(path).Length != model.SizeBytes)
        {
            return false;
        }

        try
        {
            VerifyChecksum(path, model);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void VerifyChecksum(string path, WhisperModelInfo model)
    {
        using var stream = File.OpenRead(path);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(stream, hash);
        string actual = WhisperModelCatalog.ToHex(hash);
        string expected = model.Sha256.ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new ModelChecksumMismatchException(path, expected, actual);
        }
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

    private static long StopwatchStart() => Environment.TickCount64;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best effort — the temp file is cleaned up on the next attempt
        }
    }
}
