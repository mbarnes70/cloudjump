using System.Text.Json;

namespace CloudJump.App.Services;

using CloudJump.Core.Settings;

/// <summary>
/// Response from the /v1/models endpoint.
/// </summary>
public sealed class ModelsResponse
{
    /// <summary>The list of available models.</summary>
    public List<ModelInfo> Data { get; set; } = new();

    /// <summary>Object type (always "list").</summary>
    public string Object { get; set; } = "list";
}

/// <summary>
/// Information about a model.
/// </summary>
public sealed class ModelInfo
{
    /// <summary>Model identifier (used in API calls).</summary>
    public string Id { get; set; } = "";

    /// <summary>Object type (always "model").</summary>
    public string Object { get; set; } = "model";

    /// <summary>Organization that owns the model.</summary>
    public string OwnedBy { get; set; } = "";
}

/// <summary>
/// Connection test result for a service.
/// </summary>
public sealed class ConnectionTestResult
{
    /// <summary>Whether the connection test passed.</summary>
    public bool IsConnected { get; set; }

    /// <summary>Error message if the test failed.</summary>
    public string? Error { get; set; }

    /// <summary>Connection status for UI display.</summary>
    public ConnectionStatus Status { get; set; } = ConnectionStatus.Unknown;

    public static ConnectionTestResult Success() => new() { IsConnected = true, Status = ConnectionStatus.Connected };

    public static ConnectionTestResult Failure(string error, ConnectionStatus status) => new() { IsConnected = false, Error = error, Status = status };
}

/// <summary>
/// Client for querying the /v1/models endpoint and testing connections.
/// </summary>
public sealed class ModelsApiClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string? _apiKey;

    /// <summary>
    /// Creates a new ModelsApiClient.
    /// </summary>
    /// <param name="baseUrl">The base URL of the OpenAI-compatible endpoint (e.g., "http://192.168.5.70:8096/v1").</param>
    /// <param name="apiKey">Optional API key for authentication.</param>
    /// <param name="timeoutSeconds">Request timeout in seconds.</param>
    public ModelsApiClient(string baseUrl, string? apiKey = null, int timeoutSeconds = 30)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("Base URL cannot be empty.", nameof(baseUrl));

        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;

        _httpClient = new HttpClient();
        _httpClient.Timeout = TimeSpan.FromSeconds(timeoutSeconds);

        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
        }
    }

    /// <summary>
    /// Fetches the list of available models from the endpoint.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of model IDs, or empty list on failure.</returns>
    public async Task<List<string>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{_baseUrl}/models";
            var response = await _httpClient.GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new List<string>();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var modelsResponse = System.Text.Json.JsonSerializer.Deserialize<ModelsResponse>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return modelsResponse?.Data?.Select(m => m.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList() ?? new List<string>();
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new List<string>();
        }
        catch (HttpRequestException)
        {
            return new List<string>();
        }
        catch (Exception)
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Tests the connection to the endpoint by querying /v1/models.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Connection test result with error categorization.</returns>
    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{_baseUrl}/models";
            var response = await _httpClient.GetAsync(url, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return ConnectionTestResult.Success();
            }

            // Categorize error by status code
            var status = response.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => ConnectionStatus.Failed,
                System.Net.HttpStatusCode.Forbidden => ConnectionStatus.Failed,
                _ => ConnectionStatus.Failed
            };

            return ConnectionTestResult.Failure(
                $"Server returned {(int)response.StatusCode} ({response.StatusCode})",
                status);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ConnectionTestResult.Failure("Connection timed out", ConnectionStatus.Failed);
        }
        catch (HttpRequestException ex)
        {
            return ConnectionTestResult.Failure($"Host unreachable: {ex.Message}", ConnectionStatus.Failed);
        }
        catch (Exception ex)
        {
            return ConnectionTestResult.Failure($"Test failed: {ex.Message}", ConnectionStatus.Failed);
        }
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
    }
}
