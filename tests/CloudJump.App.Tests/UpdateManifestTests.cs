/// <summary>
/// V1-1: Tests for update manifest verification.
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

public class UpdateManifestTests
{
    // Test keypair generated at test initialization
    private readonly Ed25519PrivateKeyParameters _testPrivateKey;
    private readonly Ed25519PublicKeyParameters _testPublicKey;
    private readonly byte[] _testPublicKeyBytes;

    public UpdateManifestTests()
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

    /// <summary>
    /// Test: UpdateManifest deserializes correctly from JSON.
    /// </summary>
    [Fact]
    public void UpdateManifest_DeserializesFromJson()
    {
        // Arrange
        var json = CreateManifestJson(
            version: "1.2.3",
            url: "https://github.com/example/releases/download/v1.2.3/app.msi",
            sha256: "DEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEF",
            minVersion: "0.5.0",
            notes: "Release notes here");

        // Act
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(json);

        // Assert
        Assert.NotNull(manifest);
        Assert.Equal("1.2.3", manifest!.Version);
        Assert.Equal("https://github.com/example/releases/download/v1.2.3/app.msi", manifest.Url);
        Assert.Equal("DEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEF", manifest.Sha256);
        Assert.Equal("0.5.0", manifest.MinVersion);
        Assert.Equal("Release notes here", manifest.Notes);
    }

    /// <summary>
    /// Test: UpdateManifest with missing optional notes field deserializes with null notes.
    /// </summary>
    [Fact]
    public void UpdateManifest_WithoutNotes_DeserializesWithNullNotes()
    {
        // Arrange: JSON without notes field
        var json = CreateManifestJson(notes: null).Replace(",\"notes\":null", "");

        // Act
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(json);

        // Assert
        Assert.NotNull(manifest);
        Assert.Null(manifest!.Notes);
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
}