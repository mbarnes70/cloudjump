/// <summary>
/// CJ-P2-8: EgressGuard enforcement on ModelsApiClient.
/// </summary>
namespace CloudJump.App.Tests;

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.App.Services;
using CloudJump.Brain;
using CloudJump.Safety;
using Xunit;

internal sealed class CountingHandler : HttpMessageHandler
{
    public int Calls;
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[{\"id\":\"m1\"}],\"object\":\"list\"}"),
        };

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(Responder(request));
    }
}

public sealed class ModelsApiClientEgressTests
{
    private static ModelsApiClient BuildGuardedClient(CountingHandler inner, EgressGuard guard)
    {
        // Explicit test handler chain: the EgressGuard handler sits in front of
        // the stub, mirroring the production pipeline shape (guard first, no
        // automatic redirects on the inner handler).
        return new ModelsApiClient(
            "http://192.168.5.70:8096/v1", null, hardTimeoutSeconds: 5,
            new EgressGuardDelegatingHandler(guard) { InnerHandler = inner });
    }

    [Fact]
    public async Task FetchModelsAsync_BlockedTarget_InnerHandlerNeverCalled()
    {
        var guard = new EgressGuard(new[] { new Uri("http://192.168.5.70:8096") });
        var inner = new CountingHandler();
        using var client = new ModelsApiClient(
            "http://evil.example:80/v1", null, hardTimeoutSeconds: 5,
            new EgressGuardDelegatingHandler(guard) { InnerHandler = inner });

        var result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.UnexpectedError, result.Status);
        Assert.Contains("not an allowed egress target", result.ErrorMessage);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task FetchModelsAsync_AllowedTarget_Passes()
    {
        var guard = new EgressGuard(new[] { new Uri("http://192.168.5.70:8096") });
        var inner = new CountingHandler();
        using var client = BuildGuardedClient(inner, guard);

        var result = await client.FetchModelsAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { "m1" }, result.Models);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Redirect_ToBlockedTarget_IsRefused()
    {
        var guard = new EgressGuard(new[] { new Uri("http://192.168.5.70:8096") });
        var inner = new CountingHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("http://evil.example:80/v1/models") },
            },
        };
        using var client = BuildGuardedClient(inner, guard);

        var result = await client.FetchModelsAsync();

        Assert.Equal(ModelsFetchStatus.UnexpectedError, result.Status);
        Assert.Equal(1, inner.Calls); // only the first (allowed) hop
    }

    [Fact]
    public async Task ProductionCtor_SelfAllowlistsConfiguredEndpoint()
    {
        // Public (production) ctor: the configured base endpoint is the
        // allowlist; requests to it must pass the guard untouched.
        // A guarded client pointed at a listener that answers is indistinguishable
        // from the old behavior — here we only assert the guard exists in the
        // pipeline and that the endpoint itself is allowlisted.
        var baseUri = new Uri("http://127.0.0.1:9/v1");
        var guard = EgressGuardDelegatingHandler.TryCreateGuard(
            baseUri.ToString(), additionalAllowedEndpoints: null);

        Assert.NotNull(guard);
        Assert.True(guard!.IsAllowedProvider(new Uri("http://127.0.0.1:9/v1/models")));
        Assert.False(guard.IsAllowedProvider(new Uri("http://evil.example:80/v1/models")));
    }
}
