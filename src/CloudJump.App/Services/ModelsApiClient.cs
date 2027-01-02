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

    /// <summary>
    /// Neutral "service optional / endpoint unset" result (t_3aa15ceb fix 2):
    /// deliberately NOT <see cref="ConnectionStatus.Failed"/> so an unconfigured
    /// optional service (TTS in v1) never paints the connection dot red.
    /// </summary>
    public static ConnectionTestResult NotConfigured(string message) => new() { IsConnected = false, Error = null, Status = ConnectionStatus.NotConfigured };
}

/// <summary>
/// Typed outcome of a models fetch (FB-11: no silent/unknown failure states).
/// Every ModelsApiClient network call resolves to exactly one of these — the
/// caller never has to guess whether an empty result means "no models" or
/// "something went wrong".
/// </summary>
public enum ModelsFetchStatus
{
    /// <summary>Endpoint answered 2xx and the model list was parsed.</summary>
    Success,

    /// <summary>No endpoint URL was configured; no network attempt was made.</summary>
    NotConfigured,

    /// <summary>The request exceeded the hard timeout (10 s ceiling).</summary>
    Timeout,

    /// <summary>The endpoint answered with a non-success HTTP status (e.g. 401).</summary>
    HttpError,

    /// <summary>DNS/connect/send failure (host unreachable, socket error, etc.).</summary>
    NetworkError,

    /// <summary>Anything else (malformed JSON, unexpected response shape, etc.).</summary>
    UnexpectedError,
}

/// <summary>
/// Result of <see cref="ModelsApiClient.FetchModelsAsync"/>: a typed status
/// plus the model list (populated only on <see cref="ModelsFetchStatus.Success"/>)
/// and a human-readable error message for every non-success status.
/// </summary>
public sealed class ModelsFetchResult
{
    private ModelsFetchResult(ModelsFetchStatus status, IReadOnlyList<string> models, string? errorMessage)
    {
        Status = status;
        Models = models;
        ErrorMessage = errorMessage;
    }

    /// <summary>Typed outcome; drives UI error states (FB-11).</summary>
    public ModelsFetchStatus Status { get; }

    /// <summary>Model IDs; empty unless <see cref="Status"/> is Success.</summary>
    public IReadOnlyList<string> Models { get; }

    /// <summary>Human-readable reason for every non-success status; null on success.</summary>
    public string? ErrorMessage { get; }

    /// <summary>True only when the fetch fully succeeded.</summary>
    public bool IsSuccess => Status == ModelsFetchStatus.Success;

    public static ModelsFetchResult Success(IReadOnlyList<string> models) =>
        new(ModelsFetchStatus.Success, models, null);

    public static ModelsFetchResult NotConfigured(string message) =>
        new(ModelsFetchStatus.NotConfigured, Array.Empty<string>(), message);

    public static ModelsFetchResult Timeout(string message) =>
        new(ModelsFetchStatus.Timeout, Array.Empty<string>(), message);

    public static ModelsFetchResult HttpError(string message) =>
        new(ModelsFetchStatus.HttpError, Array.Empty<string>(), message);

    public static ModelsFetchResult NetworkError(string message) =>
        new(ModelsFetchStatus.NetworkError, Array.Empty<string>(), message);

    public static ModelsFetchResult UnexpectedError(string message) =>
        new(ModelsFetchStatus.UnexpectedError, Array.Empty<string>(), message);
}

/// <summary>
/// Client for querying the /v1/models endpoint and testing connections.
/// </summary>
/// <remarks>
/// FB-11 (never-silent contract): every network call in this client is bounded
/// by a hard timeout of <see cref="DefaultHardTimeoutSeconds"/> seconds
/// (enforced via a linked CancellationTokenSource AND HttpClient.Timeout), and
/// every failure path resolves to a typed result — there is no path that leaves
/// the caller waiting indefinitely or fails silently. The only exception is an
/// explicitly caller-cancelled token on <see cref="FetchModelsAsync"/>, which
/// propagates OperationCanceledException per standard .NET semantics.
/// </remarks>
public sealed class ModelsApiClient : IDisposable
{
    /// <summary>
    /// Hard ceiling on every network call (FB-11). Instances constructed through
    /// the public constructor can never exceed this, regardless of the
    /// <c>timeoutSeconds</c> argument (values above the ceiling are clamped).
    /// </summary>
    public const int DefaultHardTimeoutSeconds = 10;

    private const string NotConfiguredMessage =
        "Endpoint not configured — enter a service URL (e.g. http://host:port/v1) in Settings first.";

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly TimeSpan _hardTimeout;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Creates a new ModelsApiClient.
    /// </summary>
    /// <param name="baseUrl">The base URL of the OpenAI-compatible endpoint (e.g., "http://192.168.5.70:8096/v1"). Empty/whitespace is allowed: network methods then return the typed NotConfigured state instead of throwing (FB-11).</param>
    /// <param name="apiKey">Optional API key for authentication. The key is OPTIONAL by design — many OpenAI-compatible endpoints (e.g. LAN servers) require none; a missing key is never treated as "not configured".</param>
    /// <param name="timeoutSeconds">Per-instance HttpClient timeout in seconds. Clamped to [1, <see cref="DefaultHardTimeoutSeconds"/>] so the hard ceiling always wins.</param>
    public ModelsApiClient(string baseUrl, string? apiKey = null, int timeoutSeconds = 30)
        : this(baseUrl, apiKey, DefaultHardTimeoutSeconds, handler: null)
    {
        _httpClient.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, DefaultHardTimeoutSeconds));
    }

    /// <summary>
    /// Test-only constructor (visible to CloudJump.App.Tests via InternalsVisibleTo):
    /// injects a stub <see cref="HttpMessageHandler"/> and an explicit hard timeout
    /// so timeout/success/failure paths are exercised without real network I/O.
    /// </summary>
    internal ModelsApiClient(string baseUrl, string? apiKey, int hardTimeoutSeconds, HttpMessageHandler? handler)
    {
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl.Trim().TrimEnd('/');
        _apiKey = apiKey;
        _hardTimeout = TimeSpan.FromSeconds(hardTimeoutSeconds);

        // CJ-P2-8: when no explicit test handler is injected (the production
        // path always goes through the public ctor with handler == null), the
        // pipeline enforces the EgressGuard provider allowlist — the client
        // may only talk to its own configured base endpoint (from Settings),
        // and redirects are verified against the same allowlist instead of
        // being followed blindly. Explicit test handlers are untouched.
        _httpClient = handler is null
            ? CreateGuardedHandler(_baseUrl)
            : new HttpClient(handler, disposeHandler: true);
        _httpClient.Timeout = _hardTimeout;

        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
        }
    }

    /// <summary>
    /// CJ-P2-8: builds the production HTTP pipeline with EgressGuard
    /// enforcement. The allowlist is exactly the configured base endpoint
    /// (provider endpoints come from user Settings; that IS the configured
    /// allowlist), so requests only ever leave for the endpoint the user
    /// configured. Unparseable base URLs stay unguarded — the request then
    /// fails at send time exactly as before (an empty/unconfigured baseUrl
    /// never reaches the network anyway; see NotConfigured paths).
    /// </summary>
    private static HttpClient CreateGuardedHandler(string baseUrl)
    {
        HttpMessageHandler pipeline =
            CloudJump.Brain.EgressGuardDelegatingHandler.TryCreateGuard(baseUrl, additionalAllowedEndpoints: null)
                is { } guard
            ? new CloudJump.Brain.EgressGuardDelegatingHandler(guard)
                { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } }
            : new HttpClientHandler { AllowAutoRedirect = false };
        return new HttpClient(pipeline, disposeHandler: true);
    }

    /// <summary>
    /// Fetches the list of available models with a typed outcome (FB-11).
    /// Never hangs: bounded by the hard timeout; every failure maps to a
    /// <see cref="ModelsFetchStatus"/> instead of an empty list.
    /// </summary>
    /// <param name="cancellationToken">Caller cancellation token. If the CALLER cancels, OperationCanceledException propagates (standard semantics); a timeout produces <see cref="ModelsFetchStatus.Timeout"/>.</param>
    /// <returns>Typed result: Success (with model IDs), NotConfigured (no network attempt), Timeout, HttpError, NetworkError or UnexpectedError.</returns>
    public async Task<ModelsFetchResult> FetchModelsAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_baseUrl))
            return ModelsFetchResult.NotConfigured(NotConfiguredMessage);

        using var timeoutCts = new CancellationTokenSource(_hardTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            var url = $"{_baseUrl}/models";
            using var response = await _httpClient.GetAsync(url, linked.Token);

            if (!response.IsSuccessStatusCode)
            {
                return ModelsFetchResult.HttpError($"Server returned {(int)response.StatusCode} ({response.StatusCode})");
            }

            var json = await response.Content.ReadAsStringAsync(linked.Token);
            var modelsResponse = JsonSerializer.Deserialize<ModelsResponse>(json, JsonOptions);
            var ids = modelsResponse?.Data?
                .Select(m => m.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();

            if (ids is null)
            {
                return ModelsFetchResult.UnexpectedError("Models response did not contain a model list.");
            }

            return ModelsFetchResult.Success(ids);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Hard timeout fired (linked CTS or HttpClient.Timeout) — the caller
            // did NOT cancel, so this is a genuine timeout, not a cancellation.
            return ModelsFetchResult.Timeout(
                $"Request to {_baseUrl}/models timed out after {(int)_hardTimeout.TotalSeconds} second(s).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller-initiated cancellation: propagate per standard .NET semantics.
            throw;
        }
        catch (HttpRequestException ex)
        {
            return ModelsFetchResult.NetworkError($"Host unreachable or network error: {ex.Message}");
        }
        catch (JsonException ex)
        {
            return ModelsFetchResult.UnexpectedError($"Could not parse models response: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ModelsFetchResult.UnexpectedError($"Unexpected error fetching models: {ex.Message}");
        }
    }

    /// <summary>
    /// LEGACY-COMPATIBLE wrapper around <see cref="FetchModelsAsync"/> (FB-11 slice
    /// must not force MainWindow call-site changes): returns the model list on
    /// success and an EMPTY list on any failure — identical to the pre-FB-11
    /// behavior. New code should prefer <see cref="FetchModelsAsync"/>, which
    /// distinguishes the failure modes instead of collapsing them.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of model IDs, or empty list on failure/not-configured (legacy contract).</returns>
    public async Task<List<string>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await FetchModelsAsync(cancellationToken);
            return result.IsSuccess ? result.Models.ToList() : new List<string>();
        }
        catch (OperationCanceledException)
        {
            // Legacy contract: this method never threw, even on caller cancellation.
            return new List<string>();
        }
    }

    /// <summary>
    /// Tests the connection to the endpoint by querying /v1/models.
    /// Bounded by the same hard timeout as <see cref="FetchModelsAsync"/> (FB-11
    /// never-silent contract): always completes within the timeout with either a
    /// Success result or a typed Failure result.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Connection test result with error categorization.</returns>
    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_baseUrl))
            return ConnectionTestResult.Failure(NotConfiguredMessage, ConnectionStatus.Failed);

        using var timeoutCts = new CancellationTokenSource(_hardTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            var url = $"{_baseUrl}/models";
            using var response = await _httpClient.GetAsync(url, linked.Token);

            if (response.IsSuccessStatusCode)
            {
                return ConnectionTestResult.Success();
            }

            return ConnectionTestResult.Failure(
                $"Server returned {(int)response.StatusCode} ({response.StatusCode})",
                ConnectionStatus.Failed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ConnectionTestResult.Failure("Connection timed out", ConnectionStatus.Failed);
        }
        catch (HttpRequestException ex)
        {
            return ConnectionTestResult.Failure($"Host unreachable: {ex.Message}", ConnectionStatus.Failed);
        }
        catch (Exception ex)
        {
            // Includes caller-initiated cancellation (legacy behavior: reported as
            // a generic test failure rather than throwing).
            return ConnectionTestResult.Failure($"Test failed: {ex.Message}", ConnectionStatus.Failed);
        }
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
    }
}