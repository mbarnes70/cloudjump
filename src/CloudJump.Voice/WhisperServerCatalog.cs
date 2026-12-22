using System.Security.Cryptography;
using System.Text;

namespace CloudJump.Voice;

/// <summary>
/// Catalog entry for the whisper.cpp server binary (whisper-server.exe).
/// The server is downloaded from the official whisper.cpp GitHub releases
/// and SHA-256 verified before execution (fail-closed security model).
/// </summary>
public sealed record WhisperServerInfo
{
    public WhisperServerInfo(
        string fileName,
        long sizeBytes,
        string downloadUrl,
        string sha256)
    {
        FileName = fileName;
        SizeBytes = sizeBytes;
        DownloadUrl = downloadUrl;
        Sha256 = sha256;
    }

    /// <summary>The expected on-disk file name.</summary>
    public string FileName { get; init; }

    /// <summary>Exact expected size in bytes.</summary>
    public long SizeBytes { get; init; }

    /// <summary>Direct download URL (GitHub release asset).</summary>
    public string DownloadUrl { get; init; }

    /// <summary>Expected SHA-256 hex (lowercase) of the downloaded file.</summary>
    public string Sha256 { get; init; }
}

/// <summary>
/// Catalog for the whisper.cpp server executable. The server binary is
/// not bundled in the MSI (per user decision), so users download it on
/// demand from the official whisper.cpp releases. Pinned to a specific
/// release URL with SHA-256 verification (fail-closed: never execute unverified).
/// </summary>
/// <remarks>
/// Download URL: https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip
/// Official whisper.cpp release asset (build tag b5907). The pinned SHA-256 and
/// size were computed locally on 2026-12-21 from the downloaded official asset.
/// The ZIP places all files under a leading "Release/" directory; the downloader
/// strips that prefix so whisper-server.exe and its DLLs land in the destination.
/// This build does not ship MinGW runtime DLLs (they are not required by it).
/// </remarks>
public static class WhisperServerCatalog
{
    /// <summary>
    /// SHA-256 of the pinned whisper-bin-x64.zip (build b5907). Computed locally
    /// from the downloaded official GitHub release asset on 2026-12-21. The
    /// archive contains whisper-server.exe and its runtime DLLs under Release/.
    /// </summary>
    public const string ServerSha256 = "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b";

    /// <summary>
    /// Direct download URL for the pinned whisper-bin-x64.zip (official
    /// whisper.cpp GitHub release asset, build tag b5907). Contains
    /// whisper-server.exe and its runtime DLLs under a leading Release/
    /// directory, which the downloader strips during extraction.
    /// </summary>
    public const string ServerDownloadUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip";

    /// <summary>
    /// Exact size in bytes of the pinned asset (verified 2026-12-21).
    /// </summary>
    public const long ServerSizeBytes = 9_168_428;

    /// <summary>
    /// The catalog entry for the whisper server (whisper-server.exe).
    /// </summary>
    public static WhisperServerInfo Server { get; } = new(
        fileName: "whisper-server.exe",
        sizeBytes: ServerSizeBytes,
        downloadUrl: ServerDownloadUrl,
        sha256: ServerSha256);

    /// <summary>
    /// The expected on-disk file name of the server executable. In the ZIP it
    /// lives under Release/; the downloader strips that prefix.
    /// </summary>
    public const string ExpectedExeName = "whisper-server.exe";

    /// <summary>
    /// Formats a SHA-256 hash as lowercase hex — normalizes expected vs computed.
    /// </summary>
    public static string ToHex(ReadOnlySpan<byte> hash)
    {
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
        {
            sb.Append(b.ToString("x2"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Computes the lowercase-hex SHA-256 of a byte array.
    /// </summary>
    public static string HashHex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return ToHex(hash);
    }
}