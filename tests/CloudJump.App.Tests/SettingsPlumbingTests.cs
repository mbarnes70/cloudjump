/// <summary>
/// Unit tests for T1 settings plumbing (DPAPI round-trip, scrubber coverage,
/// models parsing, connection-test mapping, SettingsValidator + Clone).
/// Tests are headless; fakes/loopback only; no external network.
/// </summary>
namespace CloudJump.App.Tests;

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App.Security;
using CloudJump.App.Services;
using CloudJump.Brain;
using CloudJump.Core.Settings;
using Xunit;

public sealed class SettingsPlumbingTests
{
    #region DPAPI Key Storage Tests

    [Fact]
    public void DpapiKeyStore_StoreAndRetrieve_ReturnsExactKey()
    {
        string serviceName = "test-dpapi-" + Guid.NewGuid().ToString("N")[..8];
        string testKey = "sk-test-key-with-regex-special-chars.+*?=^$|()[]{}";

        try
        {
            // Arrange & Act
            DpapiKeyStore.StoreKey(serviceName, testKey);
            string? retrieved = DpapiKeyStore.RetrieveKey(serviceName);

            // Assert
            Assert.NotNull(retrieved);
            Assert.Equal(testKey, retrieved);
        }
        finally
        {
            DpapiKeyStore.DeleteKey(serviceName);
        }
    }

    [Fact]
    public void DpapiKeyStore_DeleteKey_ThenRetrieve_ReturnsNull()
    {
        string serviceName = "test-dpapi-delete-" + Guid.NewGuid().ToString("N")[..8];
        string testKey = "test-api-key-12345";

        try
        {
            // Arrange
            DpapiKeyStore.StoreKey(serviceName, testKey);
            Assert.True(DpapiKeyStore.HasKey(serviceName));

            // Act
            DpapiKeyStore.DeleteKey(serviceName);
            string? retrieved = DpapiKeyStore.RetrieveKey(serviceName);

            // Assert
            Assert.False(DpapiKeyStore.HasKey(serviceName));
            Assert.Null(retrieved);
        }
        finally
        {
            DpapiKeyStore.DeleteKey(serviceName);
        }
    }

    [Fact]
    public void DpapiKeyStore_StoreTwice_ThenRetrieve_ReturnsLatest()
    {
        string serviceName = "test-dpapi-overwrite-" + Guid.NewGuid().ToString("N")[..8];
        string firstKey = "first-key-12345";
        string secondKey = "second-key-67890";

        try
        {
            // Act
            DpapiKeyStore.StoreKey(serviceName, firstKey);
            DpapiKeyStore.StoreKey(serviceName, secondKey);
            string? retrieved = DpapiKeyStore.RetrieveKey(serviceName);

            // Assert
            Assert.NotNull(retrieved);
            Assert.Equal(secondKey, retrieved);
            Assert.NotEqual(firstKey, retrieved);
        }
        finally
        {
            DpapiKeyStore.DeleteKey(serviceName);
        }
    }

    [Fact]
    public void DpapiKeyStore_EmptyKey_ThenHasKey_ReturnsFalse()
    {
        string serviceName = "test-dpapi-empty-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            // Act - StoreKey with empty/whitespace key should take the delete path
            DpapiKeyStore.StoreKey(serviceName, "");
            DpapiKeyStore.StoreKey(serviceName, "   ");

            // Assert - HasKey should be false after storing empty key
            Assert.False(DpapiKeyStore.HasKey(serviceName));
        }
        finally
        {
            DpapiKeyStore.DeleteKey(serviceName);
        }
    }

    [Fact]
    public void DpapiKeyStore_CorruptedFile_ThenRetrieve_ReturnsNull()
    {
        string serviceName = "test-dpapi-corrupt-" + Guid.NewGuid().ToString("N")[..8];
        string validKey = "valid-key-before-corruption";

        try
        {
            // Arrange - Store a valid key first
            DpapiKeyStore.StoreKey(serviceName, validKey);
            Assert.NotNull(DpapiKeyStore.RetrieveKey(serviceName));

            // Corrupt the file directly
            string keyPath = GetKeyPath(serviceName);
            File.WriteAllBytes(keyPath, new byte[] { 0xFF, 0xFE, 0xFD, 0xFC, 0xFB });

            // Act - Retrieve should return null for corrupted data
            string? retrieved = DpapiKeyStore.RetrieveKey(serviceName);

            // Assert
            Assert.Null(retrieved);
            // File should be cleaned up (best-effort delete)
            Assert.False(File.Exists(keyPath));
        }
        finally
        {
            DpapiKeyStore.DeleteKey(serviceName);
        }
    }

    private static string GetKeyPath(string serviceName)
    {
        // Duplicate the internal logic for test verification
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "CloudJump", "keys", $"{serviceName}.key");
    }

    #endregion

    #region SecretScrubber Tests

    [Fact]
    public void SecretScrubber_KnownKeyValue_ReplacedWithScrubbed()
    {
        // Key with regex special characters to prove escaping works
        string knownKey = "my-api-key.+*?=^$|()[]{}";
        string input = $"Using key {knownKey} for authentication";

        string result = SecretScrubber.Scrub(input, new[] { knownKey });

        Assert.DoesNotContain(knownKey, result);
        Assert.Contains("<scrubbed>", result);
    }

    [Fact]
    public void SecretScrubber_BrainPatterns_AppliedViaDelegation()
    {
        // Test Bearer token pattern
        string input1 = "Authorization: Bearer my-secret-token-12345";
        string result1 = SecretScrubber.Scrub(input1);
        Assert.Contains("Bearer <scrubbed>", result1);
        Assert.DoesNotContain("my-secret-token-12345", result1);

        // Test sk-* pattern (OpenAI-style key)
        string input2 = "Error using sk-abcdef1234567890abcdef1234567890ab";
        string result2 = SecretScrubber.Scrub(input2);
        Assert.Contains("<scrubbed>", result2);
        Assert.DoesNotContain("sk-abcdef1234567890abcdef1234567890ab", result2);

        // Test query-param secret pattern
        string input3 = "GET /endpoint?api_key=secret-api-key-123 HTTP/1.1";
        string result3 = SecretScrubber.Scrub(input3);
        Assert.Contains("api_key=<scrubbed>", result3);
        Assert.DoesNotContain("secret-api-key-123", result3);
    }

    [Fact]
    public void SecretScrubber_EmptyInput_Passthrough()
    {
        Assert.Equal("", SecretScrubber.Scrub(""));
    }

    #endregion

    #region ModelsApiClient Tests (Loopback HTTP)

    [Fact]
    public async Task ModelsApiClient_GetModels_ValidJson_ReturnsModelIds()
    {
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            ctx.Response.ContentType = "application/json";
            string json = JsonSerializer.Serialize(new
            {
                data = new[] { new { id = "m1" }, new { id = "m2" } }
            });
            return LoopbackHttpServer.ServeTextAsync(ctx, json, ct);
        });

        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'));

        List<string> models = await client.GetModelsAsync();

        Assert.Equal(2, models.Count);
        Assert.Contains("m1", models);
        Assert.Contains("m2", models);
    }

    [Fact]
    public async Task ModelsApiClient_GetModels_NonSuccessStatus_ReturnsEmptyList()
    {
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            ctx.Response.StatusCode = 401;
            return LoopbackHttpServer.ServeTextAsync(ctx, "Unauthorized", ct);
        });

        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'));

        List<string> models = await client.GetModelsAsync();

        Assert.Empty(models);
    }

    [Fact]
    public async Task ModelsApiClient_GetModels_MalformedJson_ReturnsEmptyList()
    {
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            ctx.Response.ContentType = "application/json";
            return LoopbackHttpServer.ServeTextAsync(ctx, "{ invalid json }", ct);
        });

        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'));

        List<string> models = await client.GetModelsAsync();

        Assert.Empty(models);
    }

    [Fact]
    public async Task ModelsApiClient_GetModels_Timeout_ReturnsEmptyList()
    {
        // Server that never responds
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            // Never respond - simulate timeout
            return Task.Delay(Timeout.Infinite, ct);
        });

        // Client with very short timeout
        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'), null, timeoutSeconds: 1);

        List<string> models = await client.GetModelsAsync();

        Assert.Empty(models);
    }

    #endregion

    #region Connection-Test Status Mapping Tests

    [Fact]
    public async Task ModelsApiClient_TestConnection_200_ReturnsConnected()
    {
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            ctx.Response.ContentType = "application/json";
            string json = JsonSerializer.Serialize(new { data = new object[0] });
            return LoopbackHttpServer.ServeTextAsync(ctx, json, ct);
        });

        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'));

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.True(result.IsConnected);
        Assert.Equal(ConnectionStatus.Connected, result.Status);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task ModelsApiClient_TestConnection_401_ReturnsFailedWith401Message()
    {
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.ContentType = "application/json";
            return LoopbackHttpServer.ServeTextAsync(ctx, "{}", ct);
        });

        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'));

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.False(result.IsConnected);
        Assert.Equal(ConnectionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("401", result.Error!);
    }

    [Fact]
    public async Task ModelsApiClient_TestConnection_Timeout_ReturnsFailedWithTimedOutMessage()
    {
        using var server = new LoopbackHttpServer((ctx, ct) =>
        {
            // Never respond
            return Task.Delay(Timeout.Infinite, ct);
        });

        using var client = new ModelsApiClient(server.BaseAddress.ToString().TrimEnd('/'), null, timeoutSeconds: 1);

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.False(result.IsConnected);
        Assert.Equal(ConnectionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("timed out", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ModelsApiClient_TestConnection_UnreachableHost_ReturnsFailedWithUnreachableMessage()
    {
        // Use a hostname that will fail DNS resolution immediately
        // This triggers HttpRequestException with "Host unreachable" message
        using var client = new ModelsApiClient("http://host-that-does-not-exist.invalid:12345/v1", null, timeoutSeconds: 5);

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.False(result.IsConnected);
        Assert.Equal(ConnectionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("Host unreachable", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region SettingsValidator Tests

    [Fact]
    public void SettingsValidator_EmptyLlmEndpoint_ReturnsError()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "";

        SettingsValidationResult result = SettingsValidator.Validate(settings);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("LlmEndpoint"));
    }

    [Fact]
    public void SettingsValidator_InvalidLlmEndpoint_ReturnsError()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "not-a-url";

        SettingsValidationResult result = SettingsValidator.Validate(settings);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("LlmEndpoint"));
    }

    [Fact]
    public void SettingsValidator_EmptyLlmModel_ReturnsError()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmModel = "";

        SettingsValidationResult result = SettingsValidator.Validate(settings);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("LlmModel"));
    }

    [Fact]
    public void SettingsValidator_InvalidTtsEndpoint_ReturnsError()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.TtsEndpoint = "ftp://invalid-protocol.com";

        SettingsValidationResult result = SettingsValidator.Validate(settings);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("TtsEndpoint"));
    }

    [Fact]
    public void SettingsValidator_ValidConfig_ReturnsNoErrors()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "http://192.168.1.100:8096/v1";
        settings.Connections.LlmModel = "qwen4-35b";
        settings.Connections.TtsEndpoint = "http://127.0.0.1:8080/v1";

        SettingsValidationResult result = SettingsValidator.Validate(settings);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void SettingsValidator_TtsEndpointUnset_ReturnsNoErrors()
    {
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "http://192.168.1.100:8096/v1";
        settings.Connections.LlmModel = "qwen4-35b";
        settings.Connections.TtsEndpoint = ""; // Unset - should be OK

        SettingsValidationResult result = SettingsValidator.Validate(settings);

        // TtsEndpoint is optional, should not cause error when empty
        Assert.True(result.IsValid, "TtsEndpoint unset should not cause validation error. Errors: " + string.Join("; ", result.Errors));
        Assert.Empty(result.Errors);
    }

    #endregion

    #region ConnectionSettings.Clone Tests

    [Fact]
    public void ConnectionSettings_Clone_DeepCopiesLastTestResults()
    {
        // Arrange
        var original = new ConnectionSettings
        {
            LlmEndpoint = "http://127.0.0.1:8096/v1",
            LlmModel = "qwen4-35b",
            ApiKeyEnvVar = "TEST_API_KEY",
            TtsEndpoint = "http://127.0.0.1:8080/v1"
        };
        original.LastTestResults.LlmStatus = ConnectionStatus.Connected;
        original.LastTestResults.LlmError = "Was connected before";
        original.LastTestResults.TtsStatus = ConnectionStatus.Failed;
        original.LastTestResults.TtsError = "No TTS";
        original.LastTestResults.LastTestedAt = DateTimeOffset.UtcNow;

        // Act
        ConnectionSettings clone = original.Clone();

        // Mutate the clone
        clone.LastTestResults.LlmStatus = ConnectionStatus.Unknown;
        clone.LastTestResults.LlmError = "Updated";
        clone.LastTestResults.TtsStatus = ConnectionStatus.Connected;
        clone.LastTestResults.TtsError = "Fixed";
        clone.LastTestResults.LastTestedAt = DateTimeOffset.UtcNow.AddHours(1);

        // Assert - Original unchanged
        Assert.Equal(ConnectionStatus.Connected, original.LastTestResults.LlmStatus);
        Assert.Equal("Was connected before", original.LastTestResults.LlmError);
        Assert.Equal(ConnectionStatus.Failed, original.LastTestResults.TtsStatus);
        Assert.Equal("No TTS", original.LastTestResults.TtsError);
        Assert.NotNull(original.LastTestResults.LastTestedAt);

        Assert.Equal(ConnectionStatus.Unknown, clone.LastTestResults.LlmStatus);
        Assert.Equal("Updated", clone.LastTestResults.LlmError);
        Assert.Equal(ConnectionStatus.Connected, clone.LastTestResults.TtsStatus);
        Assert.Equal("Fixed", clone.LastTestResults.TtsError);
    }

    #endregion
}

/// <summary>
/// Loopback HTTP server for testing ModelsApiClient without external network calls.
/// Starts an HttpListener on 127.0.0.1 with a random port.
/// </summary>
public sealed class LoopbackHttpServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public LoopbackHttpServer(Func<HttpListenerContext, CancellationToken, Task> handler)
    {
        int port = GetFreePort();
        BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseAddress.ToString());
        _listener.Start();
        _handler = handler;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public Uri BaseAddress { get; }
    private Func<HttpListenerContext, CancellationToken, Task> _handler { get; }

    public static int GetFreePort()
    {
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    public static async Task ServeTextAsync(HttpListenerContext ctx, string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.ContentType = "text/plain";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                var receiveTask = _listener.GetContextAsync();
                var completed = await Task.WhenAny(receiveTask, Task.Delay(Timeout.Infinite, ct));
                if (completed != receiveTask)
                {
                    break;
                }

                ctx = await receiveTask;
            }
            catch
            {
                break;
            }

            try
            {
                await _handler(ctx, ct);
            }
            catch
            {
                try { ctx.Response.Abort(); }
                catch { /* socket already gone */ }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); }
        catch { }
        try { _loop.Wait(TimeSpan.FromSeconds(2)); }
        catch { }
        _cts.Dispose();
    }
}