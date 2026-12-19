using System;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CloudJump.App;

/// <summary>
/// Result of an update check.
/// </summary>
public sealed record UpdateInfo(
    string Version,
    string? Url,
    string? StatusMessage
);

/// <summary>
/// Minimal update checker stub (off by default). No download, no install.
/// Manifest format: {"version": "0.5.0", "url": "https://..."}
/// </summary>
public sealed class UpdateChecker
{
    private readonly HttpClient _httpClient;

    public UpdateChecker(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
    }

    /// <summary>
    /// Checks for updates against the given manifest URL.
    /// Returns null if no update available, check failed, or manifest invalid.
    /// </summary>
    public async Task<UpdateInfo?> CheckAsync(Uri manifestUrl, CancellationToken ct = default)
    {
        if (manifestUrl == null)
            return null;

        try
        {
            using var response = await _httpClient.GetAsync(manifestUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Tolerant parsing: missing/invalid fields -> null
            if (!root.TryGetProperty("version", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.String)
                return null;

            if (!root.TryGetProperty("url", out var urlElement) ||
                urlElement.ValueKind != JsonValueKind.String)
                return null;

            var newVersionStr = versionElement.GetString();
            var downloadUrl = urlElement.GetString();

            if (string.IsNullOrWhiteSpace(newVersionStr) || string.IsNullOrWhiteSpace(downloadUrl))
                return null;

            var currentVersion = GetCurrentVersion();
            var newVersion = ParseVersion(newVersionStr);

            if (newVersion == null || currentVersion == null)
                return null;

            if (newVersion > currentVersion)
            {
                return new UpdateInfo(
                    Version: newVersionStr,
                    Url: downloadUrl,
                    StatusMessage: $"Update available: {newVersionStr}"
                );
            }

            return new UpdateInfo(
                Version: newVersionStr,
                Url: downloadUrl,
                StatusMessage: "Up to date"
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Tolerant: any parse/network error -> null (no crash)
            return null;
        }
    }

    /// <summary>
    /// Gets the current app version from assembly informational version.
    /// Falls back to "0.0.0-dev" if not available.
    /// </summary>
    private static Version? GetCurrentVersion()
    {
        var assembly = typeof(UpdateChecker).Assembly;
        var informationalVersion = assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            // AssemblyInformationalVersion may contain git hash suffix (e.g. "1.0.0+abc123")
            // Parse only the semantic version part before '+' or '-'
            var versionPart = informationalVersion.Split('+', '-')[0];
            if (Version.TryParse(versionPart, out var parsed))
                return parsed;
        }

        // Fallback to assembly version
        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion != null)
            return assemblyVersion;

        // Final fallback per spec
        return new Version(0, 0, 0);
    }

    private static Version? ParseVersion(string versionString)
    {
        if (string.IsNullOrWhiteSpace(versionString))
            return null;

        // Handle potential prefix like "v0.5.0"
        var cleaned = versionString.TrimStart('v', 'V');
        
        // Take only the semantic version part before any suffix
        cleaned = cleaned.Split('+', '-')[0];

        return Version.TryParse(cleaned, out var parsed) ? parsed : null;
    }
}