using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudJump.App;

/// <summary>
/// Result of an update check with full manifest details.
/// </summary>
public sealed record UpdateCheckResult(
    string Version,
    string? Url,
    string Sha256,
    string MinVersion,
    string? Notes,
    string StatusMessage,
    bool IsForced
);

/// <summary>
/// Full-featured update service with GitHub release feed, Ed25519 manifest verification,
/// and consent-gated self-update.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly ICryptoServiceProvider _cryptoProvider;
    private bool _disposed;

    // Public key embedded at compile time (hex-encoded 32 bytes)
    // Generated from packaging/updater-key/public.pem
    // See generate-key.md for key generation instructions
    internal const string EMBEDDED_PUBLIC_KEY_HEX = "F4E7AF7A443C33BAF31837AA17540381CC578CDCE25F43C92A6D4084FC158574";

    // Default update feed URL — GitHub 'latest' redirects to the newest release's assets.
    // Assets are FLAT under the tag: update-manifest.json and update-manifest.sig
    private const string UPDATE_FEED_BASE = "https://github.com/mbarnes70/cloudjump/releases/latest/download/update-manifest.json";

    /// <summary>
    /// Creates an UpdateService with the given HTTP client and crypto provider.
    /// The cryptoProvider is REQUIRED for signature verification (fail-closed design).
    /// </summary>
    public UpdateService(HttpClient? httpClient = null, ICryptoServiceProvider? cryptoProvider = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _cryptoProvider = cryptoProvider ?? throw new ArgumentNullException(nameof(cryptoProvider), "Crypto provider is required for signature verification (fail-closed).");
    }

    /// <summary>
    /// Checks for updates against the manifest URL.
    /// Returns null if no update available, check failed, or manifest invalid.
    /// </summary>
    public async Task<UpdateCheckResult?> CheckAsync(Uri? manifestUrl, CancellationToken ct = default)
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

            // Read raw bytes for verification
            var manifestBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

            // Try to download signature - MANDATORY for verification
            var sigUrl = new Uri(manifestUrl.AbsoluteUri.Replace("update-manifest.json", "update-manifest.sig"));
            byte[]? signatureBytes = null;

            try
            {
                using var sigResponse = await _httpClient.GetAsync(sigUrl, ct).ConfigureAwait(false);
                if (sigResponse.IsSuccessStatusCode)
                {
                    signatureBytes = await sigResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    // Signature fetch failed (404, etc.) - fail closed, no verification possible
                    return null;
                }
            }
            catch
            {
                // Signature fetch failed (network, etc.) - fail closed, no verification possible
                return null;
            }

            // Parse manifest
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("version", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.String)
                return null;

            if (!root.TryGetProperty("url", out var urlElement) ||
                urlElement.ValueKind != JsonValueKind.String)
                return null;

            if (!root.TryGetProperty("sha256", out var sha256Element) ||
                sha256Element.ValueKind != JsonValueKind.String)
                return null;

            if (!root.TryGetProperty("minVersion", out var minVersionElement) ||
                minVersionElement.ValueKind != JsonValueKind.String)
                return null;

            var newVersionStr = versionElement.GetString();
            var downloadUrl = urlElement.GetString();
            var expectedSha256 = sha256Element.GetString();
            var minVersion = minVersionElement.GetString();
            var notes = root.TryGetProperty("notes", out var notesElement) ? notesElement.GetString() : null;

            if (string.IsNullOrWhiteSpace(newVersionStr) ||
                string.IsNullOrWhiteSpace(downloadUrl) ||
                string.IsNullOrWhiteSpace(expectedSha256) ||
                string.IsNullOrWhiteSpace(minVersion))
                return null;

            // Verify signature - MANDATORY (fail closed)
            if (signatureBytes == null || signatureBytes.Length != 64)
            {
                // Missing or malformed signature - fail closed
                return null;
            }

            if (!_cryptoProvider.VerifySignature(manifestBytes, signatureBytes))
            {
                // Signature verification failed - fail closed
                return null;
            }

            var currentVersion = GetCurrentVersion();
            var newVersion = ParseVersion(newVersionStr);

            if (newVersion == null || currentVersion == null)
                return null;

            // Check minimum version requirement
            if (currentVersion < ParseVersion(minVersion))
            {
                return new UpdateCheckResult(
                    Version: newVersionStr,
                    Url: downloadUrl,
                    Sha256: expectedSha256,
                    MinVersion: minVersion,
                    Notes: "Your version is below minimum required for update",
                    StatusMessage: $"Minimum version {minVersion} required for update",
                    IsForced: true
                );
            }

            if (newVersion > currentVersion)
            {
                return new UpdateCheckResult(
                    Version: newVersionStr,
                    Url: downloadUrl,
                    Sha256: expectedSha256,
                    MinVersion: minVersion,
                    Notes: notes,
                    StatusMessage: $"Update available: {newVersionStr}",
                    IsForced: false
                );
            }

            // Feed version is not newer than the running version: no update.
            // Return null per the documented contract ("null if no update
            // available") so consumers never offer a same-version reinstall
            // (AUDIT-updater-feed-v0.1.1 F2).
            return null;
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
    /// Checks for updates using the default feed URL (GitHub latest release).
    /// </summary>
    public async Task<UpdateCheckResult?> CheckForCurrentVersionAsync(CancellationToken ct = default)
    {
        // Use the latest feed directly - no version formatting needed
        return await CheckAsync(new Uri(UPDATE_FEED_BASE), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Installs the downloaded MSI and relaunches the application.
    /// </summary>
    /// <param name="msiPath">Path to the downloaded MSI file.</param>
    /// <param name="expectedSha256">Expected SHA-256 hash of the MSI (for final verification).</param>
    /// <param name="parentWindow">Parent window for the consent dialog (optional).</param>
    /// <param name="isForced">If true, shows forced-update language requiring installation.</param>
    /// <returns>True if installation was initiated, false if user declined or verification failed.</returns>
    public async Task<bool> InstallAndRelaunchAsync(string msiPath, string expectedSha256, Window? parentWindow = null, bool isForced = false)
    {
        if (string.IsNullOrWhiteSpace(msiPath) || !File.Exists(msiPath))
            return false;

        // Final verification of MSI hash (fail closed)
        var verified = await VerifyMsiHashAsync(msiPath, expectedSha256).ConfigureAwait(false);
        if (!verified)
            return false;

        // Consent prompt - V1 simple MessageBox
        var result = false;
        if (parentWindow != null)
        {
            // Use ContentDialog for WinUI 3.
            // ContentDialog.ShowAsync() MUST run on the UI thread that owns the
            // XamlRoot. Callers may reach us via ConfigureAwait(false) chains
            // (thread-pool thread), which would throw a wrong-thread COMException
            // and break the install path entirely (AUDIT-updater-feed-v0.1.1 F1,
            // HIGH). Marshal onto the dispatcher before showing the dialog.
            // (DispatcherQueue.TryEnqueue returns bool, so bridge via TCS;
            // the continuation after the await resumes on the UI thread.)
            ContentDialogResult dialogResult = default;
            var dialogCompleted = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!parentWindow.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    var (dialogTitle, dialogContent, primaryButton) = isForced
                        ? ("Update Required", "A newer version of CloudJump is required. Install now? The application will restart after installation.", "Install & Restart")
                        : ("Update Available", "A new version of CloudJump is ready to install.\n\nDo you want to install it now? The application will restart after installation.", "Install & Restart");
                    var dialog = new ContentDialog
                    {
                        Title = dialogTitle,
                        Content = dialogContent,
                        PrimaryButtonText = primaryButton,
                        CloseButtonText = "Later",
                        XamlRoot = parentWindow.Content.XamlRoot,
                        DefaultButton = ContentDialogButton.Primary
                    };
                    var dialogResultInner = await dialog.ShowAsync();
                    dialogCompleted.TrySetResult(dialogResultInner);
                }
                catch (Exception ex)
                {
                    dialogCompleted.TrySetException(ex);
                }
            }))
            {
                // Dispatcher queue shut down (app closing) - treat as cancelled.
                return false;
            }
            dialogResult = await dialogCompleted.Task;
            result = dialogResult == ContentDialogResult.Primary;
        }
        else
        {
            // Fallback for non-UI contexts (should not happen in normal usage)
            return false;
        }

        if (!result)
            return false;

        // Launch msiexec for silent/passive install
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "msiexec.exe",
                Arguments = $"/i \"{msiPath}\" /passive /norestart",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null)
                return false;

            // Wait for installation to complete (with timeout)
            var completed = await Task.Run(() => process.WaitForExit(120_000)).ConfigureAwait(false);
            if (!completed)
            {
                try { process.Kill(); } catch { }
                return false;
            }

            if (process.ExitCode != 0 && process.ExitCode != 1641 && process.ExitCode != 3010)
            {
                // Non-success exit code (1641=success reboot initiated, 3010=success reboot required)
                return false;
            }

            // Relaunch the application
            var currentProcessPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(currentProcessPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = currentProcessPath,
                    UseShellExecute = true
                });
            }

            // Exit the current application
            Application.Current?.Exit();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Downloads an MSI file to the local updates directory.
    /// Returns the path to the downloaded file, or null on failure.
    /// </summary>
    public async Task<string?> DownloadMsiAsync(string url, string expectedSha256, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string? tempPath = null;
        try
        {
            var updatesDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "updates"
            );

            Directory.CreateDirectory(updatesDir);

            var fileName = Path.GetFileName(new Uri(url).LocalPath) ?? "update.msi";
            var localPath = Path.Combine(updatesDir, fileName);

            using var response = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            tempPath = localPath + ".tmp";
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
            {
                await response.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            // Verify SHA-256
            using var sha256 = SHA256.Create();
            using var fileStream = File.OpenRead(tempPath);
            var actualHash = BitConverter.ToString(await sha256.ComputeHashAsync(fileStream, ct).ConfigureAwait(false))
                .Replace("-", "").ToLowerInvariant();

            if (!string.Equals(actualHash, expectedSha256.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(tempPath);
                return null;
            }

            // Rename to final location
            if (File.Exists(localPath))
                File.Delete(localPath);
            File.Move(tempPath, localPath);

            return localPath;
        }
        catch
        {
            // Cleanup: remove any partial .tmp file on download/verification failure
            if (tempPath is not null && File.Exists(tempPath))
                File.Delete(tempPath);
            return null;
        }
    }

    /// <summary>
    /// Verifies an MSI file's SHA-256 hash matches the expected value.
    /// </summary>
    public async Task<bool> VerifyMsiHashAsync(string msiPath, string expectedSha256, CancellationToken ct = default)
    {
        if (!File.Exists(msiPath))
            return false;

        try
        {
            using var sha256 = SHA256.Create();
            using var fileStream = File.OpenRead(msiPath);
            var actualHash = BitConverter.ToString(await sha256.ComputeHashAsync(fileStream, ct).ConfigureAwait(false))
                .Replace("-", "").ToLowerInvariant();

            return string.Equals(actualHash, expectedSha256.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the current app version from assembly informational version.
    /// Falls back to "0.0.0-dev" if not available.
    /// </summary>
    private static Version? GetCurrentVersion()
    {
        var assembly = typeof(UpdateService).Assembly;
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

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

    private void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _httpClient?.Dispose();
            }
            _disposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}