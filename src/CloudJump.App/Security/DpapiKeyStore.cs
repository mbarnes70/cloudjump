namespace CloudJump.App.Security;

/// <summary>
/// Secure API key storage using Windows DPAPI (Data Protection API).
/// Keys are encrypted with the user's credentials and never stored in plaintext.
/// </summary>
public static class DpapiKeyStore
{
    private const string Entropy = "CloudJump.ApiKey.v1";

    /// <summary>
    /// Stores an API key securely using DPAPI.
    /// </summary>
    /// <param name="serviceName">The service identifier (e.g., "llm", "tts").</param>
    /// <param name="apiKey">The API key to store.</param>
    public static void StoreKey(string serviceName, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            throw new ArgumentException("Service name cannot be empty.", nameof(serviceName));

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            DeleteKey(serviceName);
            return;
        }

        var data = System.Text.Encoding.UTF8.GetBytes(apiKey);
        var entropyBytes = System.Text.Encoding.UTF8.GetBytes(Entropy + serviceName);
        var protectedData = System.Security.Cryptography.ProtectedData.Protect(
            data, entropyBytes, System.Security.Cryptography.DataProtectionScope.CurrentUser);

        var path = GetKeyPath(serviceName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, protectedData);
    }

    /// <summary>
    /// Retrieves an API key from DPAPI storage.
    /// </summary>
    /// <param name="serviceName">The service identifier.</param>
    /// <returns>The decrypted API key, or null if not found or decryption fails.</returns>
    public static string? RetrieveKey(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return null;

        var path = GetKeyPath(serviceName);
        if (!File.Exists(path))
            return null;

        try
        {
            var protectedData = File.ReadAllBytes(path);
            var entropyBytes = System.Text.Encoding.UTF8.GetBytes(Entropy + serviceName);
            var data = System.Security.Cryptography.ProtectedData.Unprotect(
                protectedData, entropyBytes, System.Security.Cryptography.DataProtectionScope.CurrentUser);

            return System.Text.Encoding.UTF8.GetString(data);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Decryption failed (e.g., different user, corrupted data) - treat as missing
            try { File.Delete(path); } catch { }
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes a stored API key.
    /// </summary>
    public static void DeleteKey(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return;

        var path = GetKeyPath(serviceName);
        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// Checks if a key exists for the given service.
    /// </summary>
    public static bool HasKey(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return false;

        var path = GetKeyPath(serviceName);
        return File.Exists(path);
    }

    private static string GetKeyPath(string serviceName)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "CloudJump", "keys", $"{serviceName}.key");
    }
}
