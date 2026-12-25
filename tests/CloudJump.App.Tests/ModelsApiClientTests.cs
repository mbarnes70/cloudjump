/// <summary>
/// FB-11 service-slice tests for ModelsApiClient: typed not-configured / timeout /
/// http-error / network-error / success states, the 10 s hard-timeout ceiling, and
/// the never-silent contract (no task may pend forever).
/// Uses a stub HttpMessageHandler only — NO real network is touched.
/// </summary>
namespace CloudJump.App.Tests;

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App.Services;
using CloudJump.Core.Settings;
using Xunit;

/// <summary>
/// Stub HTTP handler that records requests and delegates to a supplied responder.
/// Never performs real I/O; the responder decides what (if anything) comes back.
/// </summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
    private int _count;

    public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    /// <summary>Number of SendAsync invocations (0 proves "no network attempt").</summary>
    public int RequestCount => Volatile.Read(ref _count);

    /// <summary>Most recent request seen (for header assertions).</summary>
    public HttpRequestMessage? LastRequest { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _count);
        LastRequest = request;
        return await _responder(request, cancellationToken);
    }
}

public sealed class ModelsApiClientTests
{
    // Handler stubs reused across tests.

    private static StubHttpHandler HangingHandler() =>
        new(async (_, ct) =>
        {
            // Never respond unless cancelled — simulates an unresponsive endpoint.
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

    private static StubHttpHandler OkJsonHandler(string json) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }));

    private static StubHttpHandler StatusHandler(HttpStatusCode status) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        }));

    private static StubHttpHandler ThrowingHandler(Exception ex) =>
        new((_, _) => Task.FromException<HttpResponseMessage>(ex));

    private const string ValidModelsJson =
        """{"object":"list","data":[{"id":"model-a","object":"model","owned_by":"x"},{"id":"model-b","object":"model","owned_by":"x"}]}""";

    // === Hard timeout ceiling ===

    [Fact]
    public void DefaultHardTimeout_Is10Seconds()
    {
        Assert.Equal(10, ModelsApiClient.DefaultHardTimeoutSeconds);
    }

    // === (a) Endpoint not configured — typed state, NO network attempt ===

    [Fact]
    public async Task FetchModels_EmptyEndpoint_ReturnsNotConfigured_WithoutNetworkAttempt()
    {
        var handler = ThrowingHandler(new InvalidOperationException("network must not be attempted"));
        using var client = new ModelsApiClient("", "some-key", hardTimeoutSeconds: 1, handler);

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.NotConfigured, result.Status);
        Assert.False(result.IsSuccess);
        Assert.Empty(result.Models);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("not configured", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task FetchModels_WhitespaceEndpoint_ReturnsNotConfigured_WithoutNetworkAttempt()
    {
        var handler = ThrowingHandler(new InvalidOperationException("network must not be attempted"));
        using var client = new ModelsApiClient("   ", null, hardTimeoutSeconds: 1, handler);

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.NotConfigured, result.Status);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task TestConnection_UnconfiguredEndpoint_ReturnsTypedFailure_WithoutNetworkAttempt()
    {
        var handler = ThrowingHandler(new InvalidOperationException("network must not be attempted"));
        using var client = new ModelsApiClient("", null, hardTimeoutSeconds: 1, handler);

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.False(result.IsConnected);
        Assert.Equal(ConnectionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("not configured", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task GetModels_LegacyContract_EmptyEndpoint_ReturnsEmptyList_NoThrow()
    {
        // Pre-FB-11 the constructor threw ArgumentException on empty baseUrl; the
        // typed slice replaces that with a silent-but-correct empty list (legacy
        // GetModelsAsync contract) and no network attempt.
        using var client = new ModelsApiClient("", null);

        List<string> models = await client.GetModelsAsync();

        Assert.Empty(models);
    }

    // === (b) Timeout — typed state, never-silent (task always completes) ===

    [Fact]
    public async Task FetchModels_HangingEndpoint_ReturnsTimeout_AndTaskAlwaysCompletes()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 1, HangingHandler());

        Stopwatch sw = Stopwatch.StartNew();
        Task<ModelsFetchResult> task = client.FetchModelsAsync();

        // Never-silent contract: the task must complete on its own (well under the
        // 10 s guard below) — it must never pend forever.
        Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(task, completed);

        ModelsFetchResult result = await task;
        sw.Stop();

        Assert.Equal(ModelsFetchStatus.Timeout, result.Status);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8),
            $"expected the 1 s hard timeout to fire promptly, took {sw.Elapsed}");
    }

    [Fact]
    public async Task TestConnection_HangingEndpoint_ReturnsFailedWithTimedOutMessage()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 1, HangingHandler());

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.False(result.IsConnected);
        Assert.Equal(ConnectionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("timed out", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetModels_LegacyContract_Timeout_StillReturnsEmptyList()
    {
        // Legacy wrapper contract (SettingsPlumbingTests pins this via loopback):
        // timeouts must keep yielding an empty list, never an exception.
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 1, HangingHandler());

        List<string> models = await client.GetModelsAsync();

        Assert.Empty(models);
    }

    // === (c) HTTP / network errors — typed states ===

    [Fact]
    public async Task FetchModels_Http401_ReturnsHttpError_WithStatusCodeInMessage()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5, StatusHandler(HttpStatusCode.Unauthorized));

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.HttpError, result.Status);
        Assert.Empty(result.Models);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("401", result.ErrorMessage!);
    }

    [Fact]
    public async Task FetchModels_NetworkError_ReturnsNetworkError_WithCauseInMessage()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            ThrowingHandler(new HttpRequestException("socket boom")));

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.NetworkError, result.Status);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("socket boom", result.ErrorMessage!);
    }

    [Fact]
    public async Task TestConnection_401_StillMapsToFailedWith401Message()
    {
        // Pins the legacy message shape that SettingsPlumbingTests asserts on.
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            StatusHandler(HttpStatusCode.Unauthorized));

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.Equal(ConnectionStatus.Failed, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("401", result.Error!);
    }

    // === (d) Success path still works ===

    [Fact]
    public async Task FetchModels_Success_ReturnsModelIds()
    {
        var handler = OkJsonHandler(ValidModelsJson);
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5, handler);

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.Success, result.Status);
        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { "model-a", "model-b" }, result.Models);
        Assert.Null(result.ErrorMessage);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task FetchModels_SendsBearerAuthorizationHeader_WhenKeyConfigured()
    {
        var handler = OkJsonHandler("""{"object":"list","data":[]}""");
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", "test-key", hardTimeoutSeconds: 5, handler);

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.True(result.IsSuccess);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal("Bearer test-key", handler.LastRequest!.Headers.Authorization?.ToString());
    }

    [Fact]
    public async Task FetchModels_EmptyDataList_ReturnsSuccessWithNoModels()
    {
        // A reachable endpoint reporting zero models is a SUCCESS, not a failure —
        // the whole point of FB-11's typed states.
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            OkJsonHandler("""{"object":"list","data":[]}"""));

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.Success, result.Status);
        Assert.Empty(result.Models);
    }

    [Fact]
    public async Task TestConnection_200_ReturnsConnected()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            OkJsonHandler("""{"object":"list","data":[]}"""));

        ConnectionTestResult result = await client.TestConnectionAsync();

        Assert.True(result.IsConnected);
        Assert.Equal(ConnectionStatus.Connected, result.Status);
        Assert.Null(result.Error);
    }

    // === Malformed responses never fail silently ===

    [Fact]
    public async Task FetchModels_MalformedJson_ReturnsUnexpectedError()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            OkJsonHandler("{ invalid json }"));

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.UnexpectedError, result.Status);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task FetchModels_NullPayload_ReturnsUnexpectedError()
    {
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            OkJsonHandler("null"));

        ModelsFetchResult result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.UnexpectedError, result.Status);
        Assert.NotNull(result.ErrorMessage);
    }

    // === Caller cancellation semantics (new typed API only) ===

    [Fact]
    public async Task FetchModels_CallerCancelledMidFlight_ThrowsOperationCanceled()
    {
        // Hanging handler observes the token; caller cancels at 200 ms (well
        // inside the 5 s hard timeout) → OperationCanceledException propagates.
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            HangingHandler());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.FetchModelsAsync(cts.Token));
    }

    [Fact]
    public async Task GetModels_LegacyContract_CallerCancelledMidFlight_ReturnsEmptyList_NoThrow()
    {
        // Legacy wrapper kept its old swallow-everything contract (never threw),
        // even for caller-initiated cancellation mid-flight.
        using var client = new ModelsApiClient("http://127.0.0.1:9/v1", null, hardTimeoutSeconds: 5,
            HangingHandler());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        List<string> models = await client.GetModelsAsync(cts.Token);

        Assert.Empty(models);
    }
}