using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CloudJump.App;

/// <summary>
/// Manifest entry representing an available update.
/// </summary>
public sealed record UpdateInfo(string Version, Uri Url);

/// <summary>
/// Minimal update checker stub (Phase 4). Off-by-default; raised/return
/// a result the UI can show as a one-line status message.
/// </summary>
public sealed class UpdateChecker
{
    private static readonly Version CurrentVersion = GetCurrentVersion();

    /// <summary>
    /// Reads the app's informational version from assembly metadata.
    /// Falls back to "0.0.0-dev" if unavailable.
    /// </summary>
    private static Version GetCurrentVersion()
    {
        try
        {
            var assembly = typeof(UpdateChecker).Assembly;
            var infoVersion = assembly.GetName().Version;
            return infoVersion ?? new Version(0, 0, 0);
        }
        catch
        {
            // Fall back to 0.0.0-dev if version cannot be read
            return new Version(0, 0, 0);
        }
    }

    /// <summary>
    /// Checks for an available update from the given manifest URL.
    /// Manifest JSON format: {"version": "0.5.0", "url": "https://..."}.
    /// Returns null if: manifest is invalid, version comparison fails,
    /// or no update is available.
    /// </summary>
    public async Task<UpdateInfo?> CheckAsync(Uri manifestUrl, CancellationToken ct)
    {
        if (manifestUrl is null) return null;

        try
        {
            using var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            var json = await client.GetStringAsync(manifestUrl, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;

            if (!TryParseManifest(json, out var remoteVersion, out var url))
                return null;

            // Compare versions - update if remote > current
            if (remoteVersion > CurrentVersion)
            {
                return new UpdateInfo(remoteVersion.ToString(), url);
            }
        }
        catch
        {
            // Network error, JSON error, etc. - return null, no crash.
            // This is a stub; in production we'd surface the error.
        }

        return null;
    }

    private static bool TryParseManifest(
        string json,
        out Version remoteVersion,
        out Uri url)
    {
        remoteVersion = new Version(0, 0, 0);
        url = null!;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("version", out var versionProp))
                return false;

            if (!root.TryGetProperty("url", out var urlProp))
                return false;

            var versionStr = versionProp.GetString();
            if (string.IsNullOrWhiteSpace(versionStr))
                return false;

            if (!Version.TryParse(versionStr, out var parsedVersion))
                return false;

            if (!Uri.TryCreate(urlProp.GetString(), UriKind.Absolute, out var parsedUrl))
                return false;

            remoteVersion = parsedVersion;
            url = parsedUrl;
            return true;
        }
        catch
        {
            return false;
        }
    }
}