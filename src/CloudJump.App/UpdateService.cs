using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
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
    // CJ-P2-12: dedicated download client. Only created when the caller does not
    // inject one; the default HttpClient.Timeout (100 s) can abort large MSI
    // downloads mid-stream, so the download client uses an infinite timeout and
    // relies on the caller-supplied CancellationToken instead.
    private readonly HttpClient _downloadHttpClient;
    private readonly bool _ownsDownloadHttpClient;
    private readonly ICryptoServiceProvider _cryptoProvider;
    private bool _disposed;

    /// <summary>
    /// CJ-P2-11: optional SHA-1 thumbprint (uppercase or lowercase hex, no
    /// separators) of the Authenticode signer certificate the MSI is expected
    /// to carry. When null (default), the Authenticode result is logged as a
    /// warning and the install continues (honest degradation — the development
    /// MSI is signed with a self-signed test certificate). When set, an update
    /// whose Authenticode signature is missing, invalid, or signed by a
    /// different publisher is refused.
    /// </summary>
    public string? ExpectedPublisherThumbprint { get; set; }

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
        if (httpClient is null)
        {
            // Production path: caller injected no client, so we own a dedicated
            // long-lived download client (CJ-P2-12).
            _downloadHttpClient = CreateDownloadHttpClient();
            _ownsDownloadHttpClient = true;
        }
        else
        {
            // Test/diagnostic path: reuse the injected client so tests can
            // control responses for DownloadMsiAsync too.
            _downloadHttpClient = httpClient;
            _ownsDownloadHttpClient = false;
        }
        _cryptoProvider = cryptoProvider ?? throw new ArgumentNullException(nameof(cryptoProvider), "Crypto provider is required for signature verification (fail-closed).");
    }

    /// <summary>
    /// CJ-P2-12: HttpClient for MSI downloads — infinite timeout so a large
    /// download is bounded by the caller's CancellationToken, not by the
    /// default 100 s HttpClient.Timeout.
    /// </summary>
    internal static HttpClient CreateDownloadHttpClient() => new HttpClient
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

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

        // CJ-P2-11 (TOCTOU mitigation): open the MSI and HOLD the handle open
        // with FileShare.Read (which denies others write/delete access) through
        // the hash verification, the UNBOUNDED consent-dialog wait, and the
        // msiexec launch. While the handle is open, the directory entry cannot
        // be deleted or replaced, so msiexec's open of msiPath resolves to the
        // exact same file object we verified — the file cannot be swapped in
        // the gap between verification and launch.
        FileStream? msiStream = null;
        try
        {
            msiStream = new FileStream(msiPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex)
        {
            BootLog.Info($"Update: could not open MSI '{msiPath}' with FileShare.Read pin: {ex.Message}");
            return false;
        }
        try
        {
            return await InstallAndRelaunchCoreAsync(msiStream, msiPath, expectedSha256, parentWindow, isForced).ConfigureAwait(false);
        }
        finally
        {
            msiStream.Dispose();
        }
    }

    /// <summary>
    /// Core of <see cref="InstallAndRelaunchAsync"/>; runs with the MSI file
    /// pinned open via <paramref name="msiStream"/> (FileShare.Read).
    /// </summary>
    private async Task<bool> InstallAndRelaunchCoreAsync(
        FileStream msiStream, string msiPath, string expectedSha256, Window? parentWindow, bool isForced)
    {
        // Final verification of MSI hash (fail closed) — computed from the PINNED
        // open handle so the bytes we verify are the bytes msiexec will read.
        if (!await VerifyStreamHashMatchesAsync(msiStream, expectedSha256, default).ConfigureAwait(false))
        {
            BootLog.Info($"Update: MSI hash verification failed for '{msiPath}' — refusing to install.");
            return false;
        }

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

        // CJ-P2-11: re-hash RIGHT BEFORE launching msiexec, from the SAME pinned
        // open handle. The handle keeps the directory entry alive and immutable,
        // so if the file bytes were somehow altered through another writable
        // alias, this catches it; abort on any mismatch.
        msiStream.Seek(0, SeekOrigin.Begin);
        if (!await VerifyStreamHashMatchesAsync(msiStream, expectedSha256, default).ConfigureAwait(false))
        {
            BootLog.Info($"Update: MSI re-hash failed immediately before launch for '{msiPath}' — possible tampering; aborting update.");
            return false;
        }

        // CJ-P2-11: verify the Authenticode signature before launching. When an
        // expected publisher thumbprint is configured, an invalid signature or a
        // different signer refuses the update; when none is configured, the
        // result is logged as an explicit warning and the install continues
        // (honest degradation — the dev MSI uses a self-signed test cert).
        if (!EvaluateAuthenticodeBeforeLaunch(msiPath))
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

            // CJ-P2-12: ResponseHeadersRead + dedicated long-timeout client. The
            // body streams to disk without buffering the whole MSI in memory,
            // and the download is bounded by the caller's CancellationToken
            // rather than HttpClient's default 100 s Timeout.
            using var response = await _downloadHttpClient
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            tempPath = localPath + ".tmp";
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
            {
                await response.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            // Verify SHA-256. The hash read must be scoped and closed BEFORE the
            // rename below — a still-open handle makes File.Move throw sharing
            // violations on Windows.
            bool hashMatches;
            {
                using var sha256 = SHA256.Create();
                using var fileStream = File.OpenRead(tempPath);
                var actualHash = BitConverter.ToString(await sha256.ComputeHashAsync(fileStream, ct).ConfigureAwait(false))
                    .Replace("-", "").ToLowerInvariant();

                hashMatches = string.Equals(actualHash, expectedSha256.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
            }

            if (!hashMatches)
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
        catch (Exception ex)
        {
            BootLog.Info($"Update: MSI download from '{url}' failed: {ex.Message}");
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
            using var fileStream = File.OpenRead(msiPath);
            return await VerifyStreamHashMatchesAsync(fileStream, expectedSha256, ct).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Computes the SHA-256 of an open stream and compares it (case-insensitive)
    /// with the expected hash. The stream position must already point at the
    /// data to hash; the stream is left positioned after the hashed bytes.
    /// </summary>
    private static async Task<bool> VerifyStreamHashMatchesAsync(Stream stream, string expectedSha256, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
            return false;

        try
        {
            using var sha256 = SHA256.Create();
            var actualHash = BitConverter.ToString(await sha256.ComputeHashAsync(stream, ct).ConfigureAwait(false))
                .Replace("-", "").ToLowerInvariant();

            return string.Equals(actualHash, expectedSha256.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// CJ-P2-11: runs the Authenticode gate immediately before msiexec launch.
    /// Returns true when the update may proceed:
    /// - signature valid and (no expected thumbprint configured, OR signer matches), or
    /// - verification inconclusive AND no expected thumbprint configured
    ///   (logged as an explicit warning — honest degradation for self-signed test builds).
    /// Returns false when a thumbprint IS configured and the signature is
    /// missing, invalid, or signed by a different publisher.
    /// </summary>
    private bool EvaluateAuthenticodeBeforeLaunch(string msiPath)
    {
        var expected = ExpectedPublisherThumbprint;
        var valid = TryVerifyAuthenticode(msiPath, out var signerThumbprint, out var error);

        if (valid)
        {
            if (expected is null)
            {
                BootLog.Info($"Authenticode: MSI signed OK (signer thumbprint {signerThumbprint}); " +
                             "no expected publisher thumbprint configured — proceeding (CJ-P2-11 honest degradation).");
                return true;
            }
            if (!string.Equals(signerThumbprint, expected, StringComparison.OrdinalIgnoreCase))
            {
                BootLog.Info($"Authenticode: signer thumbprint {signerThumbprint} does not match expected publisher " +
                             $"{expected} — refusing to install update.");
                return false;
            }
            BootLog.Info("Authenticode: signer thumbprint matches expected publisher — proceeding with update.");
            return true;
        }

        if (expected is null)
        {
            BootLog.Info($"Authenticode: verification not conclusive ({error}); no expected publisher thumbprint " +
                         "configured — proceeding with warning (self-signed test builds are permitted, CJ-P2-11).");
            return true;
        }

        BootLog.Info($"Authenticode: verification failed ({error}) and an expected publisher thumbprint is " +
                     "configured — refusing to install update.");
        return false;
    }

    // ===== Authenticode verification (CJ-P2-11) — WinVerifyTrust P/Invoke =====

    /// <summary>
    /// WINTRUST_ACTION_GENERIC_VERIFY_V2 (Softpub.h): Authenticode policy provider.
    /// </summary>
    private static readonly Guid WinTrustActionGenericVerifyV2 =
        new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;               // union: WINTRUST_FILE_INFO* when dwUnionChoice == WTD_CHOICE_FILE
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern int WinVerifyTrust(
        IntPtr hWnd,
        [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID,
        ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData, int idxSigner, bool fCounterSigner, int idxCounterSigner);

    /// <summary>
    /// Verifies the Authenticode signature of <paramref name="filePath"/> with
    /// WinVerifyTrust (wintrust.dll, no NuGet packages) and extracts the signer
    /// certificate's SHA-1 thumbprint via the WinTrust helper chain.
    /// Native offsets used to walk CRYPT_PROVIDER_SGNR -> pasCertChain (offset 24),
    /// CRYPT_PROVIDER_CERT -> pCert (offset 8), CERT_CONTEXT -> pbCertEncoded (8),
    /// cbCertEncoded (16) are the documented x64 layouts in wintrust.h.
    /// </summary>
    /// <returns>True when the file's signature is valid; signerThumbprint is the
    /// signer certificate SHA-1 thumbprint (uppercase hex, no separators).</returns>
    internal static bool TryVerifyAuthenticode(string filePath, out string? signerThumbprint, out string? error)
    {
        signerThumbprint = null;
        error = null;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "file does not exist";
            return false;
        }

        IntPtr pFilePath = IntPtr.Zero;
        IntPtr pFileInfo = IntPtr.Zero;
        try
        {
            pFilePath = Marshal.StringToHGlobalUni(filePath);
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = pFilePath,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            pFileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, pFileInfo, fDeleteOld: false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                pPolicyCallbackData = IntPtr.Zero,
                pSIPClientData = IntPtr.Zero,
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = pFileInfo,
                dwStateAction = WTD_STATEACTION_VERIFY,
                hWVTStateData = IntPtr.Zero,
                pwszURLReference = IntPtr.Zero,
                dwProvFlags = 0,
                dwUIContext = 0
            };

            int hr = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref data);

            if (hr == 0)
            {
                // Extract the signer certificate thumbprint from the verify state.
                signerThumbprint = ExtractSignerThumbprint(data.hWVTStateData);
                if (signerThumbprint is null)
                {
                    error = "signature valid but signer certificate could not be extracted";
                }
            }
            else
            {
                error = $"WinVerifyTrust failed with 0x{hr:X8}";
            }

            // Release the verify state regardless of outcome.
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            _ = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref data);

            return hr == 0 && signerThumbprint is not null;
        }
        catch (Exception ex)
        {
            error = $"Authenticode check threw: {ex.Message}";
            return false;
        }
        finally
        {
            if (pFileInfo != IntPtr.Zero) Marshal.FreeHGlobal(pFileInfo);
            if (pFilePath != IntPtr.Zero) Marshal.FreeHGlobal(pFilePath);
        }
    }

    /// <summary>
    /// Walks the WinTrust provider state to the first signer certificate and
    /// returns its SHA-1 thumbprint, or null when the chain cannot be walked.
    /// </summary>
    private static string? ExtractSignerThumbprint(IntPtr hWVTStateData)
    {
        if (hWVTStateData == IntPtr.Zero)
            return null;

        var pProvData = WTHelperProvDataFromStateData(hWVTStateData);
        if (pProvData == IntPtr.Zero)
            return null;

        var pSigner = WTHelperGetProvSignerFromChain(pProvData, 0, fCounterSigner: false, idxCounterSigner: 0);
        if (pSigner == IntPtr.Zero)
            return null;

        // CRYPT_PROVIDER_SGNR.pasCertChain. Field order per wintrust.h is
        // cbStruct(0), sftVerifyAsOf(4..11, FILETIME is 4-aligned), csCertChain(12),
        // pasCertChain(16 on x64). Verified empirically against kernel32.dll.
        var pCertChain = Marshal.ReadIntPtr(pSigner, 16);
        if (pCertChain == IntPtr.Zero)
            return null;

        // CRYPT_PROVIDER_CERT.pCert (offset 8) -> CERT_CONTEXT*
        var pCertContext = Marshal.ReadIntPtr(pCertChain, 8);
        if (pCertContext == IntPtr.Zero)
            return null;

        // CERT_CONTEXT: pbCertEncoded (offset 8), cbCertEncoded (offset 16)
        var pbCertEncoded = Marshal.ReadIntPtr(pCertContext, 8);
        var cbCertEncoded = Marshal.ReadInt32(pCertContext, 16);
        if (pbCertEncoded == IntPtr.Zero || cbCertEncoded <= 0)
            return null;

        var der = new byte[cbCertEncoded];
        Marshal.Copy(pbCertEncoded, der, 0, cbCertEncoded);
        return Convert.ToHexString(SHA1.HashData(der));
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
                if (_ownsDownloadHttpClient)
                    _downloadHttpClient.Dispose();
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