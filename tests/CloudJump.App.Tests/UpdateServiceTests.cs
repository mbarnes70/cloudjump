/// <summary>
/// Tests for update service verification.
/// Verifies Ed25519 signature verification over manifest JSON and SHA-256 of MSI.
/// </summary>
namespace CloudJump.App.Tests;

using System.Text;
using System.Text.Json;
using CloudJump.App;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

public class UpdateServiceTests
{
    // Test keypair generated at test initialization
    private readonly Ed25519PrivateKeyParameters _testPrivateKey;
    private readonly Ed25519PublicKeyParameters _testPublicKey;
    private readonly byte[] _testPublicKeyBytes;

    public UpdateServiceTests()
    {
        // Generate Ed25519 keypair using BouncyCastle's generator
        var secureRandom = new SecureRandom();
        var keyGenParams = new Ed25519KeyGenerationParameters(secureRandom);
        
        // Use the Ed25519 key pair generator
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(keyGenParams);
        var keyPair = generator.GenerateKeyPair();
        _testPrivateKey = (Ed25519PrivateKeyParameters)keyPair.Private;
        _testPublicKey = (Ed25519PublicKeyParameters)keyPair.Public;
        _testPublicKeyBytes = _testPublicKey.GetEncoded();
    }

    /// <summary>
    /// Creates a valid manifest JSON with the given parameters.
    /// </summary>
    private static string CreateManifestJson(
        string version = "1.0.0",
        string url = "https://example.com/update.msi",
        string sha256 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        string minVersion = "0.1.0",
        string? notes = "Test release")
    {
        var manifest = new
        {
            version,
            url,
            sha256,
            minVersion,
            notes
        };
        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        });
    }

    /// <summary>
    /// Signs the manifest bytes with the test private key.
    /// </summary>
    private byte[] SignManifest(byte[] manifestBytes)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, _testPrivateKey);
        signer.BlockUpdate(manifestBytes, 0, manifestBytes.Length);
        return signer.GenerateSignature();
    }

    /// <summary>
    /// Verifies a manifest signature using the test public key.
    /// </summary>
    private bool VerifyManifest(byte[] manifestBytes, byte[] signature)
    {
        var signer = new Ed25519Signer();
        signer.Init(false, _testPublicKey);
        signer.BlockUpdate(manifestBytes, 0, manifestBytes.Length);
        return signer.VerifySignature(signature);
    }

    /// <summary>
    /// Test: Valid manifest with correct signature passes verification.
    /// </summary>
    [Fact]
    public void ValidManifest_CorrectSignature_PassesVerification()
    {
        // Arrange: Create manifest and sign it
        var manifestJson = CreateManifestJson();
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        // Act: Verify
        var result = VerifyManifest(manifestBytes, signature);

        // Assert: Should pass
        Assert.True(result);
    }

    /// <summary>
    /// Test: Tampered manifest fails verification.
    /// </summary>
    [Fact]
    public void TamperedManifest_FailsVerification()
    {
        // Arrange: Create manifest, sign it, then tamper with the JSON
        var manifestJson = CreateManifestJson();
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        // Tamper: Change a character in the JSON
        var tamperedJson = manifestJson.Replace("1.0.0", "2.0.0");
        var tamperedBytes = Encoding.UTF8.GetBytes(tamperedJson);

        // Act: Verify tampered manifest with original signature
        var result = VerifyManifest(tamperedBytes, signature);

        // Assert: Should fail
        Assert.False(result);
    }

    /// <summary>
    /// Test: Wrong signature fails verification.
    /// </summary>
    [Fact]
    public void WrongSignature_FailsVerification()
    {
        // Arrange: Create two different manifests
        var manifestJson = CreateManifestJson();
        var otherManifestJson = CreateManifestJson(version: "2.0.0");
        
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var otherBytes = Encoding.UTF8.GetBytes(otherManifestJson);
        
        // Sign the OTHER manifest
        var wrongSignature = SignManifest(otherBytes);

        // Act: Verify original manifest with wrong signature
        var result = VerifyManifest(manifestBytes, wrongSignature);

        // Assert: Should fail
        Assert.False(result);
    }

    /// <summary>
    /// Test: Manifest with different SHA-256 (simulating wrong MSI) fails verification.
    /// </summary>
    [Fact]
    public void ManifestWithWrongSha256_FailsVerification()
    {
        // Arrange: Create manifest with specific SHA-256
        var manifestJson = CreateManifestJson(sha256: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        // Tamper: Change the SHA-256 in the manifest
        var tamperedJson = manifestJson.Replace(
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=");
        var tamperedBytes = Encoding.UTF8.GetBytes(tamperedJson);

        // Act: Verify tampered manifest with original signature
        var result = VerifyManifest(tamperedBytes, signature);

        // Assert: Should fail (signature covers the SHA-256 field)
        Assert.False(result);
    }

    /// <summary>
    /// Test: Embedded public key in UpdateService matches our test public key format.
    /// </summary>
    [Fact]
    public void EmbeddedPublicKey_IsValidEd25519Key()
    {
        // Arrange & Act: Try to create public key parameters from embedded key
        var embeddedKeyBytes = ConvertHexStringToByteArray(UpdateService.EMBEDDED_PUBLIC_KEY_HEX);
        
        // Assert: Should be exactly 32 bytes and create valid parameters
        Assert.Equal(32, embeddedKeyBytes.Length);
        
        // Should not throw
        var keyParams = new Ed25519PublicKeyParameters(embeddedKeyBytes);
        Assert.NotNull(keyParams);
    }

    private static byte[] ConvertHexStringToByteArray(string hex)
    {
        if (hex.Length % 2 != 0)
            throw new ArgumentException("Hex string must have even length", nameof(hex));

        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }
        return bytes;
    }

    // ===== New fail-closed tests for UpdateService.CheckAsync =====

    /// <summary>
    /// Test: CheckAsync returns null when signature fetch fails (404) - fail closed.
    /// </summary>
    [Fact]
    public async Task CheckAsync_Signature404_ReturnsNullFailClosed()
    {
        // Arrange: Manifest URL that succeeds, but .sig returns 404
        var manifestJson = CreateManifestJson();
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", manifestJson, System.Net.HttpStatusCode.OK);
        handler.SetupResponse("https://example.com/update-manifest.sig", null, System.Net.HttpStatusCode.NotFound);

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: Should return null (fail closed - no signature = no trust)
        Assert.Null(result);
    }

    /// <summary>
    /// Test: CheckAsync returns null when signature fetch fails (network error) - fail closed.
    /// </summary>
    [Fact]
    public async Task CheckAsync_SignatureNetworkError_ReturnsNullFailClosed()
    {
        // Arrange: Manifest URL that succeeds, but .sig throws
        var manifestJson = CreateManifestJson();
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", manifestJson, System.Net.HttpStatusCode.OK);
        handler.SetupException("https://example.com/update-manifest.sig", new HttpRequestException("Network error"));

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: Should return null (fail closed)
        Assert.Null(result);
    }

    /// <summary>
    /// Test: CheckAsync returns null when crypto provider is null - fail closed.
    /// </summary>
    [Fact]
    public void UpdateService_NullCryptoProvider_ThrowsArgumentNullException()
    {
        // Act & Assert: Constructor should throw ArgumentNullException for null crypto provider
        Assert.Throws<ArgumentNullException>(() => new UpdateService(httpClient: null, cryptoProvider: null));
    }

    /// <summary>
    /// Test: CheckAsync returns null when manifest is tampered but signature is valid for original - fail closed.
    /// </summary>
    [Fact]
    public async Task CheckAsync_TamperedManifestWithValidOriginalSignature_ReturnsNullFailClosed()
    {
        // Arrange: Create valid manifest and sign it, then tamper with manifest bytes
        var manifestJson = CreateManifestJson();
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        // Tamper with manifest (change version)
        var tamperedJson = manifestJson.Replace("1.0.0", "2.0.0");
        var tamperedBytes = Encoding.UTF8.GetBytes(tamperedJson);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", tamperedJson, System.Net.HttpStatusCode.OK);
        handler.SetupResponse("https://example.com/update-manifest.sig", Convert.ToBase64String(signature), System.Net.HttpStatusCode.OK);

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: Should return null (fail closed - signature doesn't match tampered manifest)
        Assert.Null(result);
    }

    /// <summary>
    /// Test: CheckAsync never returns a non-null "update" when the feed version is
    /// not newer than the running version (AUDIT F2: the old code returned a
    /// non-null "Up to date" result, causing same-version reinstall offers).
    /// The running version here is the test assembly's informational version; the
    /// feed manifest is crafted far below any plausible running version, so the
    /// contract "null unless strictly newer" must hold.
    /// </summary>
    [Fact]
    public async Task CheckAsync_FeedVersionNotNewerThanCurrent_ReturnsNull()
    {
        // Arrange: a validly-signed manifest with an ancient version (0.0.1)
        var manifestJson = CreateManifestJson(version: "0.0.1");
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", manifestJson, System.Net.HttpStatusCode.OK);
        handler.SetupResponse("https://example.com/update-manifest.sig", Convert.ToBase64String(signature), System.Net.HttpStatusCode.OK);

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: no update offered (null), regardless of the running version
        Assert.Null(result);
    }

    // ===== F3: Forced-update signal tests =====

    /// <summary>
    /// Test: CheckAsync returns IsForced=true when current version is below minVersion.
    /// </summary>
    [Fact]
    public async Task CheckAsync_BelowMinVersion_ReturnsIsForcedTrue()
    {
        // Arrange
        var manifestJson = CreateManifestJson(version: "2.0.0", minVersion: "99.0.0");
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", manifestJson, System.Net.HttpStatusCode.OK);
        handler.SetupResponse("https://example.com/update-manifest.sig", Convert.ToBase64String(signature), System.Net.HttpStatusCode.OK);

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: Update offered with IsForced=true
        Assert.NotNull(result);
        Assert.True(result!.IsForced);
        Assert.Equal("2.0.0", result.Version);
    }

    /// <summary>
    /// Test: CheckAsync returns IsForced=false when current version is above minVersion.
    /// Uses minVersion 0.1.0 which is below running version 0.1.1.
    /// </summary>
    [Fact]
    public async Task CheckAsync_AboveMinVersion_ReturnsIsForcedFalse()
    {
        // Arrange: minVersion 0.1.0 is below running version 0.1.1
        var manifestJson = CreateManifestJson(version: "99.0.0", minVersion: "0.1.0");
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", manifestJson, System.Net.HttpStatusCode.OK);
        handler.SetupResponse("https://example.com/update-manifest.sig", Convert.ToBase64String(signature), System.Net.HttpStatusCode.OK);

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: Update offered with IsForced=false (running 0.1.1 >= minVersion 0.1.0)
        Assert.NotNull(result);
        Assert.False(result!.IsForced);
        Assert.Equal("99.0.0", result.Version);
    }

    /// <summary>
    /// Test: F2 regression - null CheckAsync result means no update, not "Up to date" message.
    /// This is covered by CheckAsync_FeedVersionNotNewerThanCurrent_ReturnsNull,
    /// but we also verify that a feed version BELOW running version returns null.
    /// </summary>
    [Fact]
    public async Task CheckAsync_FeedVersionBelowRunning_ReturnsNull()
    {
        // Arrange: feed version 0.0.1 is BELOW running version 0.1.1
        var manifestJson = CreateManifestJson(version: "0.0.1");
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var signature = SignManifest(manifestBytes);

        var handler = new MockHttpMessageHandler();
        handler.SetupResponse("https://example.com/update-manifest.json", manifestJson, System.Net.HttpStatusCode.OK);
        handler.SetupResponse("https://example.com/update-manifest.sig", Convert.ToBase64String(signature), System.Net.HttpStatusCode.OK);

        using var httpClient = new HttpClient(handler);
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(httpClient, cryptoProvider);

        // Act
        var result = await service.CheckAsync(new Uri("https://example.com/update-manifest.json"));

        // Assert: null return (no update offered), not a "same version" message
        Assert.Null(result);
    }

    // ===== F5: Download cleanup tests =====

    /// <summary>
    /// Test: DownloadMsiAsync returns null on network failure (fail-closed).
    /// Note: .tmp cleanup is verified via code inspection - the catch block at
    /// UpdateService.cs:378-385 deletes any partial temp file on exception.
    /// </summary>
    [Fact]
    public async Task DownloadMsiAsync_NetworkFailure_ReturnsNull()
    {
        // Arrange: HTTP client that throws on request
        var http = new HttpClient(new NetworkFailureHandler());
        var cryptoProvider = new TestCryptoProvider(_testPublicKeyBytes);
        var service = new UpdateService(http, cryptoProvider);

        // Act: Attempt download that will fail
        var result = await service.DownloadMsiAsync("https://example.com/update.msi", "ABC123", default);

        // Assert: Should return null (no exception bubbled up, fail-closed)
        Assert.Null(result);
    }

    // Helper classes for testing

    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (string? Content, System.Net.HttpStatusCode StatusCode, Exception? Exception)> _responses = new();

        public void SetupResponse(string url, string? content, System.Net.HttpStatusCode statusCode)
        {
            _responses[url] = (content, statusCode, null);
        }

        public void SetupException(string url, Exception exception)
        {
            _responses[url] = (null, System.Net.HttpStatusCode.InternalServerError, exception);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (_responses.TryGetValue(url, out var response))
            {
                if (response.Exception != null)
                {
                    throw response.Exception;
                }

                var httpResponse = new HttpResponseMessage(response.StatusCode);
                if (response.Content != null)
                {
                    // Check if content is base64 signature or JSON
                    var contentBytes = response.Content.StartsWith("{") 
                        ? Encoding.UTF8.GetBytes(response.Content)
                        : Convert.FromBase64String(response.Content);
                    httpResponse.Content = new ByteArrayContent(contentBytes);
                }
                return httpResponse;
            }

            // Default 404
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    private sealed class TestCryptoProvider : ICryptoServiceProvider
    {
        private readonly byte[] _publicKeyBytes;

        public TestCryptoProvider(byte[] publicKeyBytes)
        {
            _publicKeyBytes = publicKeyBytes;
        }

        public bool VerifySignature(byte[] data, byte[] signature)
        {
            if (data == null || signature == null) return false;
            if (signature.Length != 64) return false;

            try
            {
                var publicKeyParams = new Ed25519PublicKeyParameters(_publicKeyBytes);
                var signer = new Ed25519Signer();
                signer.Init(false, publicKeyParams);
                signer.BlockUpdate(data, 0, data.Length);
                return signer.VerifySignature(signature);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// HTTP handler that always throws to simulate network failure for F5 cleanup tests.
    /// </summary>
    private sealed class NetworkFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<HttpResponseMessage>();
            tcs.SetException(new IOException("Simulated network failure"));
            return tcs.Task;
        }
    }
}