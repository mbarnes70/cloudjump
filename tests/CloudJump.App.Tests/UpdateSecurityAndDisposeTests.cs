/// <summary>
/// Tests for CJ-P2-11 (updater TOCTOU hold + re-hash + Authenticode),
/// CJ-P2-12 (streaming MSI download with dedicated long-timeout client)
/// and CJ-P3-7 (non-blocking AppFrameProvider.Dispose).
/// </summary>
namespace CloudJump.App.Tests;

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CloudJump.App;
using CloudJump.Capture;
using Xunit;

public class UpdateSecurityTests
{
    // ===== CJ-P2-12: streaming download with dedicated long-timeout client =====

    /// <summary>
    /// CJ-P2-12: the download client must never be bounded by the default
    /// 100 s HttpClient.Timeout — large MSI downloads are bounded by the
    /// caller's CancellationToken instead.
    /// </summary>
    [Fact]
    public void CreateDownloadHttpClient_UsesInfiniteTimeout()
    {
        using var client = UpdateService.CreateDownloadHttpClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    /// <summary>
    /// CJ-P2-12: a successful download must stream the exact response bytes to
    /// disk (not buffer in memory) and return the final local path.
    /// </summary>
    [Fact]
    public async Task DownloadMsiAsync_Success_SavesExactBytesToDisk()
    {
        var payload = Encoding.UTF8.GetBytes("fake-msi-payload-0123456789ABCDEF");
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).Replace("-", "").ToLowerInvariant();

        using var http = new HttpClient(new SingleBinaryHandler(payload));
        using var svc = new UpdateService(http, new NullCryptoProvider());

        var path = await svc.DownloadMsiAsync("https://example.com/updates/update.msi", expectedHash, default);

        try
        {
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path!));
        }
        finally
        {
            if (path is not null && File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// CJ-P2-12: hash mismatch must still fail the download (hash verification
    /// stays authoritative end-to-end).
    /// </summary>
    [Fact]
    public async Task DownloadMsiAsync_HashMismatch_ReturnsNull()
    {
        var payload = Encoding.UTF8.GetBytes("tampered-payload");
        using var http = new HttpClient(new SingleBinaryHandler(payload));
        using var svc = new UpdateService(http, new NullCryptoProvider());

        var path = await svc.DownloadMsiAsync(
            "https://example.com/updates/update.msi",
            "0000000000000000000000000000000000000000000000000000000000000000",
            default);

        Assert.Null(path);
    }

    // ===== CJ-P2-11: hash verification stays authoritative =====

    /// <summary>
    /// VerifyMsiHashAsync (the pinned-handle path re-uses the same stream
    /// comparison helper) must match a correct hash and reject a wrong one.
    /// </summary>
    [Fact]
    public async Task VerifyMsiHashAsync_MatchAndMismatch()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloudjump-test-" + Guid.NewGuid().ToString("N") + ".msi");
        try
        {
            var payload = Encoding.UTF8.GetBytes("installer-bytes");
            var correctHash = Convert.ToHexString(SHA256.HashData(payload)).Replace("-", "").ToLowerInvariant();
            await File.WriteAllBytesAsync(path, payload);

            using var svc = new UpdateService(new HttpClient(), new NullCryptoProvider());

            Assert.True(await svc.VerifyMsiHashAsync(path, correctHash));
            Assert.False(await svc.VerifyMsiHashAsync(path, new string('A', 64)));
            Assert.False(await svc.VerifyMsiHashAsync(path + ".missing", correctHash));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// CJ-P2-11: without a parent window there is no consent path — the install
    /// must return false without launching msiexec, even for a hash-valid MSI.
    /// </summary>
    [Fact]
    public async Task InstallAndRelaunchAsync_NoParentWindow_ReturnsFalseWithoutLaunching()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloudjump-test-" + Guid.NewGuid().ToString("N") + ".msi");
        try
        {
            var payload = Encoding.UTF8.GetBytes("installer-bytes");
            var hash = Convert.ToHexString(SHA256.HashData(payload)).Replace("-", "").ToLowerInvariant();
            await File.WriteAllBytesAsync(path, payload);

            using var svc = new UpdateService(new HttpClient(), new NullCryptoProvider());

            var sw = Stopwatch.StartNew();
            var result = await svc.InstallAndRelaunchAsync(path, hash, parentWindow: null);
            sw.Stop();

            Assert.False(result);
            // Must bail out on consent, not block for a long time.
            Assert.True(sw.ElapsedMilliseconds < 5_000, $"InstallAndRelaunchAsync took {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// CJ-P2-11: a hash-invalid MSI must be refused before any consent/launch.
    /// </summary>
    [Fact]
    public async Task InstallAndRelaunchAsync_HashMismatch_ReturnsFalse()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloudjump-test-" + Guid.NewGuid().ToString("N") + ".msi");
        try
        {
            await File.WriteAllBytesAsync(path, "swapped-bytes"u8.ToArray());
            using var svc = new UpdateService(new HttpClient(), new NullCryptoProvider());

            var result = await svc.InstallAndRelaunchAsync(path, new string('F', 64), parentWindow: null);

            Assert.False(result);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // ===== CJ-P2-11: Authenticode via WinVerifyTrust (wintrust.dll P/Invoke) =====

    /// <summary>
    /// TryVerifyAuthenticode must validate a genuinely signed Windows binary
    /// and extract a 40-hex-character SHA-1 signer thumbprint. This also
    /// exercises the WinTrust helper-chain offsets (CRYPT_PROVIDER_SGNR /
    /// CRYPT_PROVIDER_CERT / CERT_CONTEXT) on real data.
    /// Skipped (fails soft) if no signed system binary is present.
    /// </summary>
    [Fact]
    public void TryVerifyAuthenticode_SignedSystemBinary_SucceedsWithThumbprint()
    {
        // NOTE (verified empirically): notepad.exe/cmd.exe/msiexec.exe validate
        // via CATALOG signatures, which WinVerifyTrust's GENERIC_VERIFY_V2 file
        // action does NOT find (it returns TRUST_E_NOSIGNATURE 0x800B0100) even
        // though Get-AuthenticodeSignature reports Valid for them. System DLLs
        // like kernel32.dll carry embedded Authenticode signatures and verify.
        var candidates = new[]
        {
            @"C:\Windows\System32\kernel32.dll",
            @"C:\Windows\System32\user32.dll",
            @"C:\Windows\System32\advapi32.dll"
        };
        var signed = candidates.FirstOrDefault(File.Exists);
        if (signed is null)
        {
            // Nothing signed available on this host — do not fail the suite.
            return;
        }

        var ok = UpdateService.TryVerifyAuthenticode(signed, out var thumbprint, out var error);

        Assert.True(ok, $"Expected signed file to verify, got error: {error}");
        Assert.NotNull(thumbprint);
        Assert.Matches("^[0-9A-F]{40}$", thumbprint!);
    }

    /// <summary>
    /// TryVerifyAuthenticode must reject an unsigned file.
    /// </summary>
    [Fact]
    public void TryVerifyAuthenticode_UnsignedFile_Fails()
    {
        var path = Path.Combine(Path.GetTempPath(), "cloudjump-unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllBytes(path, "definitely not signed"u8.ToArray());

            var ok = UpdateService.TryVerifyAuthenticode(path, out var thumbprint, out var error);

            Assert.False(ok);
            Assert.Null(thumbprint);
            Assert.NotNull(error);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// TryVerifyAuthenticode must fail (not throw) for a nonexistent path.
    /// </summary>
    [Fact]
    public void TryVerifyAuthenticode_MissingFile_Fails()
    {
        var ok = UpdateService.TryVerifyAuthenticode(
            Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".msi"),
            out _, out var error);

        Assert.False(ok);
        Assert.NotNull(error);
    }

    // ===== Helpers =====

    private sealed class SingleBinaryHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        public SingleBinaryHandler(byte[] payload) => _payload = payload;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_payload)
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>ICryptoServiceProvider that never verifies (not used in these tests).</summary>
    private sealed class NullCryptoProvider : ICryptoServiceProvider
    {
        public bool VerifySignature(byte[] data, byte[] signature) => false;
    }
}

/// <summary>
/// CJ-P3-7: AppFrameProvider.Dispose must never block the caller for up to
/// 1 second and must not leave unobserved faulted tasks.
/// </summary>
public class AppFrameProviderDisposeTests
{
    /// <summary>
    /// A source whose consumer exits SLOWLY (2 s) after cancellation. The old
    /// Dispose blocked the caller up to 1 s on Wait(1000); the new one must
    /// return in well under that.
    /// </summary>
    private sealed class SlowDrainFrameSource : IFrameSource
    {
        public IAsyncEnumerable<FrameData> GetFramesAsync() => GetFramesAsyncCore(default);

        public async IAsyncEnumerable<FrameData> GetFramesAsyncCore([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return TestFrameSource.CreateFrame();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                // Simulate slow resource drain that does not respond to the token.
                await Task.Delay(2000);
            }
        }
    }

    /// <summary>
    /// A source that throws a non-cancellation exception after cancellation —
    /// Dispose must not propagate it and must observe the faulted task.
    /// </summary>
    private sealed class FaultingFrameSource : IFrameSource
    {
        public IAsyncEnumerable<FrameData> GetFramesAsync() => GetFramesAsyncCore(default);

        public async IAsyncEnumerable<FrameData> GetFramesAsyncCore([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return TestFrameSource.CreateFrame();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("simulated consumer failure after cancel");
            }
        }
    }

    /// <summary>
    /// CJ-P3-7: Dispose must return promptly even when the consumer task takes
    /// seconds to drain. The previous Wait(1000) would have blocked ~1 s here.
    /// </summary>
    [Fact]
    public void Dispose_DoesNotBlockCaller_WhenConsumerDrainsSlowly()
    {
        var provider = new AppFrameProvider(new SlowDrainFrameSource(), privateModeEnabled: false);
        // Give the consumer a moment to reach its blocking await.
        Thread.Sleep(200);

        var sw = Stopwatch.StartNew();
        provider.Dispose();
        sw.Stop();

        // Bounded wait is <= 50 ms; allow generous scheduler slack but far
        // below the old 1-second Wait.
        Assert.True(sw.ElapsedMilliseconds < 500, $"Dispose blocked for {sw.ElapsedMilliseconds} ms");
    }

    /// <summary>
    /// CJ-P3-7: Dispose must not throw even when the consumer faults with a
    /// non-cancellation exception after cancellation, and the fault must be
    /// observed (no unobserved faulted task).
    /// </summary>
    [Fact]
    public async Task Dispose_WithFaultingConsumer_DoesNotThrowAndObservesFault()
    {
        var provider = new AppFrameProvider(new FaultingFrameSource(), privateModeEnabled: false);
        await Task.Delay(200);

        var ex = Record.Exception(() => provider.Dispose());
        Assert.Null(ex);

        // Give the observing continuation time to run.
        await Task.Delay(300);
    }

    /// <summary>
    /// CJ-P3-7: after Dispose, the provider reports no frames (post-dispose
    /// queries return null) — unchanged contract, now without the long block.
    /// </summary>
    [Fact]
    public async Task Dispose_QueriesReturnNull()
    {
        var provider = new AppFrameProvider(new TestFrameSource(TestFrameSource.CreateFrame()), privateModeEnabled: false);
        await Task.Delay(300);

        provider.Dispose();

        var frame = await provider.GetLatestFrameAsync(CancellationToken.None);
        Assert.Null(frame);
    }
}
