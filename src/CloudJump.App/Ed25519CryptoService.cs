using System;

namespace CloudJump.App;

/// <summary>
/// Provides cryptographic services for update verification.
/// Interface for dependency injection and testing.
/// </summary>
public interface ICryptoServiceProvider
{
    /// <summary>
    /// Verifies an Ed25519 signature over the given data.
    /// </summary>
    /// <param name="data">The raw bytes to verify (manifest JSON)</param>
    /// <param name="signature">The 64-byte Ed25519 signature</param>
    /// <returns>True if the signature is valid, false otherwise</returns>
    bool VerifySignature(byte[] data, byte[] signature);
}

/// <summary>
/// Ed25519 signature verification using BouncyCastle.
/// Embedded public key from packaging/updater-key/public.pem.
/// </summary>
public sealed class Ed25519CryptoService : ICryptoServiceProvider
{
    // Embedded public key bytes (raw 32 bytes, not SubjectPublicKeyInfo DER)
    private readonly byte[] _publicKeyBytes;

    public Ed25519CryptoService()
    {
        // Parse the embedded hex public key to bytes
        _publicKeyBytes = ConvertHexStringToByteArray(UpdateService.EMBEDDED_PUBLIC_KEY_HEX);
    }

    public bool VerifySignature(byte[] data, byte[] signature)
    {
        if (data == null || signature == null)
            return false;

        if (signature.Length != 64)
            return false;

        try
        {
            // Create Ed25519 public key parameters from raw 32-byte key
            var publicKeyParams = new Org.BouncyCastle.Crypto.Parameters.Ed25519PublicKeyParameters(_publicKeyBytes);

            var signer = new Org.BouncyCastle.Crypto.Signers.Ed25519Signer();
            signer.Init(false, publicKeyParams);
            signer.BlockUpdate(data, 0, data.Length);
            return signer.VerifySignature(signature);
        }
        catch
        {
            return false;
        }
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