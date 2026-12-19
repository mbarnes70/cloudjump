using System.Security.Cryptography;
using System.Text;

namespace CloudJump.Voice;

/// <summary>One downloadable whisper.cpp model (DESIGN.md §6.5, user decision 2026-12-16).</summary>
public sealed record WhisperModelInfo
{
    public WhisperModelInfo(string key, string displayName, long sizeBytes, string downloadUrl, string sha256, bool isDefault)
    {
        Key = key;
        DisplayName = displayName;
        SizeBytes = sizeBytes;
        DownloadUrl = downloadUrl;
        Sha256 = sha256;
        IsDefault = isDefault;
    }

    /// <summary>Stable machine-readable id ("small", "turbo").</summary>
    public string Key { get; init; }

    /// <summary>Human-readable label for the Settings / onboarding UI.</summary>
    public string DisplayName { get; init; }

    /// <summary>Exact expected size in bytes (from the pinned Hugging Face revision).</summary>
    public long SizeBytes { get; init; }

    /// <summary>Hugging Face URL pinned to an immutable revision.</summary>
    public string DownloadUrl { get; init; }

    /// <summary>Expected SHA-256 of the file (Hugging Face LFS oid of the pinned revision).</summary>
    public string Sha256 { get; init; }

    /// <summary>Whether this model is the default selection.</summary>
    public bool IsDefault { get; init; }

    /// <summary>Last path segment of the download URL — the on-disk file name.</summary>
    public string FileName => DownloadUrl.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
}

/// <summary>
/// The two shipped model options (user decision 2026-12-16): <c>whisper small</c>
/// as the default (faster on CPU) and <c>whisper turbo</c> for better accuracy,
/// offered in Settings. Both are pinned to an immutable Hugging Face revision
/// with SHA-256 verification after download (Freefall's distribution pattern).
///
/// Pinning note: the revision and LFS SHA-256 oids below were read from the
/// Hugging Face API at implementation time (ggerganov/whisper.cpp @
/// 5359861c739e955e79d9a303bcbc70fb988958b1). File sizes differ from the
/// ~250 MB / ~1.1 GB estimates in DESIGN.md because the canonical full-precision
/// GGML files were chosen (487 MB small, 1.6 GB turbo).
/// </summary>
public static class WhisperModelCatalog
{
    /// <summary>Hugging Face revision the URLs are pinned to (immutable by HF semantics).</summary>
    public const string PinnedRevision = "5359861c739e955e79d9a303bcbc70fb988958b1";

    private const string RepoBase =
        $"https://huggingface.co/ggerganov/whisper.cpp/resolve/{PinnedRevision}";

    /// <summary>whisper small — default model.</summary>
    public static WhisperModelInfo Small { get; } = new(
        key: "small",
        displayName: "Whisper small (English + 99 languages, faster on CPU)",
        sizeBytes: 487_601_967,
        downloadUrl: $"{RepoBase}/ggml-small.bin",
        sha256: "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b",
        isDefault: true);

    /// <summary>whisper large-v3-turbo — accuracy option offered in Settings.</summary>
    public static WhisperModelInfo Turbo { get; } = new(
        key: "turbo",
        displayName: "Whisper turbo (large-v3-turbo, better accuracy)",
        sizeBytes: 1_624_555_275,
        downloadUrl: $"{RepoBase}/ggml-large-v3-turbo.bin",
        sha256: "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69",
        isDefault: false);

    /// <summary>All catalog entries.</summary>
    public static IReadOnlyList<WhisperModelInfo> All { get; } = [Small, Turbo];

    /// <summary>Looks an entry up by key; throws on an unknown key.</summary>
    public static WhisperModelInfo Get(string key)
    {
        foreach (var model in All)
        {
            if (string.Equals(model.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return model;
            }
        }

        throw new KeyNotFoundException($"Unknown whisper model '{key}'. Known: {string.Join(", ", All.Select(m => m.Key))}.");
    }

    /// <summary>Formats a SHA-256 hash as lowercase hex — normalizes expected vs computed.</summary>
    public static string ToHex(ReadOnlySpan<byte> hash)
    {
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
        {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
    }

    /// <summary>Computes the lowercase-hex SHA-256 of a byte range (used by tests and verification).</summary>
    public static string HashHex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return ToHex(hash);
    }
}
