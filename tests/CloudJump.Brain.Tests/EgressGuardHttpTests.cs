/// <summary>
/// CJ-P2-8: EgressGuard enforcement in the production HTTP pipeline.
/// </summary>
namespace CloudJump.Brain.Tests;

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Safety;
using Xunit;

/// <summary>
/// Stub handler that counts calls; the egress tests assert it is NEVER called
/// for blocked targets (blocked before any socket I/O).
/// </summary>
internal sealed class CountingHandler : HttpMessageHandler
{
    public int Calls;
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json"),
        };

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(Responder(request));
    }
}

public sealed class EgressGuardHttpTests
{
    private static readonly Uri Allowed = new("http://192.168.5.70:8096");

    private static HttpClient BuildGuardedClient(EgressGuard guard, CountingHandler inner)
    {
        return new HttpClient(new EgressGuardDelegatingHandler(guard)
        {
            InnerHandler = inner,
        })
        {
            BaseAddress = Allowed,
        };
    }

    [Fact]
    public async Task BlockedTarget_InnerHandlerIsNeverCalled_NoSocketIo()
    {
        var guard = new EgressGuard(new[] { Allowed });
        var inner = new CountingHandler();
        using var client = BuildGuardedClient(guard, inner);

        using var request = new HttpRequestMessage(HttpMethod.Post, "http://evil.example:80/v1/chat/completions")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => client.SendAsync(request));
        Assert.Contains("not an allowed egress target", ex.Message);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task AllowedTarget_PassesThroughToInnerHandler()
    {
        var guard = new EgressGuard(new[] { Allowed });
        var inner = new CountingHandler();
        using var client = BuildGuardedClient(guard, inner);

        using var request = new HttpRequestMessage(HttpMethod.Post, "http://192.168.5.70:8096/v1/chat/completions")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Redirect_ToAllowedTarget_IsFollowed()
    {
        var guard = new EgressGuard(new[] { Allowed });
        var inner = new CountingHandler
        {
            Responder = req => req.RequestUri!.AbsolutePath.Contains("/moved")
                ? new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("http://192.168.5.70:8096/v1/chat/completions") },
                }
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        using var client = BuildGuardedClient(guard, inner);

        using var request = new HttpRequestMessage(HttpMethod.Post, "http://192.168.5.70:8096/moved")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task Redirect_ToBlockedTarget_IsRefused_InnerHandlerNeverSeesIt()
    {
        var guard = new EgressGuard(new[] { Allowed });
        var inner = new CountingHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("http://evil.example:80/v1/chat/completions") },
            },
        };
        using var client = BuildGuardedClient(guard, inner);

        using var request = new HttpRequestMessage(HttpMethod.Post, "http://192.168.5.70:8096/v1/chat/completions")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => client.SendAsync(request));
        Assert.Equal(1, inner.Calls); // first (allowed) hop only; the redirect target never sent
    }

    [Fact]
    public void TryCreateGuard_SelfAllowlistsBaseUrl_AndParsesAdditional()
    {
        var guard = EgressGuardDelegatingHandler.TryCreateGuard(
            "http://192.168.5.70:8096/v1", new[] { "http://localhost:1234/" });

        Assert.NotNull(guard);
        Assert.True(guard!.IsAllowedProvider(new Uri("http://192.168.5.70:8096/v1/chat/completions")));
        Assert.True(guard.IsAllowedProvider(new Uri("http://localhost:1234/v1/models")));
        Assert.False(guard.IsAllowedProvider(new Uri("http://evil.example:80/")));
    }

    [Fact]
    public void TryCreateGuard_MalformedBaseUrl_ReturnsNull()
    {
        Assert.Null(EgressGuardDelegatingHandler.TryCreateGuard("not a url", null));
        Assert.Null(EgressGuardDelegatingHandler.TryCreateGuard(null, null));
    }

    [Fact]
    public void ProductionCtor_PipelineContainsGuardHandler_NoAutoRedirect()
    {
        var client = new OpenAiCompatibleClient(new OpenAiCompatibleClientOptions
        {
            BaseUrl = "http://192.168.5.70:8096/v1",
        });

        var delegating = Assert.IsType<EgressGuardDelegatingHandler>(client.ProductionPipeline);
        Assert.IsType<HttpClientHandler>(delegating.InnerHandler);
        Assert.False(((HttpClientHandler)delegating.InnerHandler).AllowAutoRedirect);

        // The test seam stays unguarded / untouched.
        var seamClient = new OpenAiCompatibleClient(
            new OpenAiCompatibleClientOptions { BaseUrl = "http://192.168.5.70:8096/v1" },
            new HttpClient(new CountingHandler()));
        Assert.Null(seamClient.ProductionPipeline);
    }
}
