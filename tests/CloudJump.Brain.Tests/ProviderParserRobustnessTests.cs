using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// Robustness / fuzz tests for provider-response parsing (P2-24).
/// Malformed, truncated, oversized or hostile responses must produce a clean
/// ProviderException (or a gracefully-degraded PlannerResponse) — never an
/// unhandled crash — and error bodies must be secret-scrubbed before they
/// reach exceptions. All responses are FAKE (mocked HttpMessageHandler).
/// </summary>
public sealed class ProviderParserRobustnessTests
{
    private static OpenAiCompatibleClient CreateClient(HttpMessageHandler handler)
    {
        var options = new OpenAiCompatibleClientOptions
        {
            BaseUrl = "http://localhost:1234",
            DefaultTimeoutSeconds = 10
        };
        var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        return new OpenAiCompatibleClient(options, httpClient);
    }

    private static PlannerRequest DefaultRequest() =>
        new([ChatMessage.User("Hi")], "test-model");

    private static HttpResponseMessage JsonBody(string body, string mediaType = "application/json") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    [Theory]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"unfin")]   // truncated mid-token
    [InlineData("{\"choices\":[,{\"message\":{}}]}")]                 // stray comma
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"x\"}}")]   // unbalanced braces
    [InlineData("{\"choices\":")]                                     // truncated at key
    [InlineData("12345")]                                             // wrong JSON type (number)
    [InlineData("\"just a string\"")]                                 // wrong JSON type (string)
    public async Task CompleteAsync_MalformedJson_ReturnsCleanProviderBadResponse(string body)
    {
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(DefaultRequest(), CancellationToken.None));

        Assert.NotEmpty(ex.Message);
    }

    [Theory]
    [InlineData("")]                    // empty body
    [InlineData("   ")]                 // whitespace-only
    [InlineData("\r\n\t ")]             // mixed whitespace
    public async Task CompleteAsync_EmptyOrWhitespaceBody_ReturnsCleanProviderBadResponse(string body)
    {
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(DefaultRequest(), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteAsync_NonJsonContentType_StillParsed_OrCleanFailure()
    {
        // A server that lies about its content-type must not crash either way.
        var handler = new MockHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>Gateway error</html>", Encoding.UTF8, "text/html")
            }));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(DefaultRequest(), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteAsync_EmptyChoices_ReturnsDegradedPlannerResponse()
    {
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody("{\"choices\":[]}")));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.Equal(string.Empty, result.Content);
        Assert.Null(result.ToolCalls);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task CompleteAsync_JsonNullBody_ReturnsDegradedPlannerResponse()
    {
        // A literal JSON `null` body deserializes to a null ChatCompletionResponse — degraded, not a crash.
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody("null")));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.Equal(string.Empty, result.Content);
        Assert.Null(result.ToolCalls);
    }

    [Fact]
    public async Task CompleteAsync_NullMessageAndMissingFinishReason_DegradesGracefully()
    {
        // Well-formed JSON, but message is null and finish_reason missing.
        var body = "{\"choices\":[{\"index\":0,\"message\":null,\"finish_reason\":null}],\"usage\":null}";
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.Equal(string.Empty, result.Content);
        Assert.Equal("stop", result.FinishReason); // missing/null finish_reason defaults to "stop"
    }

    [Fact]
    public async Task CompleteAsync_ExtraUnknownFields_Ignored()
    {
        var body = "{\"object\":\"chat.completion\",\"model\":\"m\",\"unknown_top\":42," +
            "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\",\"extra\":{}}, " +
            "\"finish_reason\":\"stop\",\"bogus\":\"x\"}],\"weird\":[1,2,3]}";
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.Equal("ok", result.Content);
    }

    [Fact]
    public async Task CompleteAsync_ToolCallWithMissingFunctionName_DegradesGracefully()
    {
        // A tool call without a function NAME is kept but with an empty name (the
        // InputPlanExecutor gate rejects unknown/empty tool names downstream).
        // CJ-P0-1: tool_calls belong INSIDE choices[i].message (the real server shape).
        var body = "{\"choices\":[{\"message\":{\"content\":\"\",\"tool_calls\":[" +
            "{\"id\":\"a\"},{\"id\":\"b\",\"function\":{\"name\":\"go\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}";
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.NotNull(result.ToolCalls);
        Assert.Equal(2, result.ToolCalls!.Count);
        Assert.Equal(string.Empty, result.ToolCalls[0].Name);
        Assert.Equal("go", result.ToolCalls[1].Name);
    }

    [Fact]
    public async Task CompleteAsync_ToolCallMissingIdAndArguments_GetsDefaults()
    {
        // CJ-P0-1: tool_calls belong INSIDE choices[i].message (the real server shape).
        var body = "{\"choices\":[{\"message\":{\"content\":\"\",\"tool_calls\":[" +
            "{\"function\":{\"name\":\"go\"}}]},\"finish_reason\":\"tool_calls\"}]}";
        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        var tc = Assert.Single(result.ToolCalls!);
        Assert.Equal("go", tc.Name);
        Assert.Equal("{}", tc.JsonArguments);
        Assert.False(string.IsNullOrEmpty(tc.Id)); // synthesized id
    }

    [Fact]
    public async Task CompleteAsync_LargePayload_MultiMB_Succeeds()
    {
        var bigContent = new string('x', 3 * 1024 * 1024);
        var body = "{\"choices\":[{\"message\":{\"content\":\"" + bigContent + "\"},\"finish_reason\":\"stop\"}]}";

        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.Equal(bigContent, result.Content);
    }

    [Fact]
    public async Task CompleteAsync_DeeplyNestedJson_CleanFailure_NoStackOverflow()
    {
        // Depth 10,000 exceeds System.Text.Json's default MaxDepth (64) — must be a clean JsonException-based failure.
        var sb = new StringBuilder();
        for (var i = 0; i < 10_000; i++) sb.Append("{\"a\":");
        sb.Append("1");
        for (var i = 0; i < 10_000; i++) sb.Append('}');
        var nestedBody = "{\"choices\":[],\"blob\":" + sb.ToString() + "}";

        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(nestedBody)));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(DefaultRequest(), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteAsync_UnicodeAndEscapeEdgeCases_ParsedCorrectly()
    {
        // Embedded quotes, escaped backslash, control char (as \u0007) and a BMP escape.
        var content = "quote:\\\" back:\\\\ bell:\\u0007 e-acute:\\u00e9";
        var body = "{\"choices\":[{\"message\":{\"content\":\"" + content + "\"},\"finish_reason\":\"stop\"}]}";

        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(DefaultRequest(), CancellationToken.None);

        Assert.Contains('"', result.Content);
        Assert.Contains('\\', result.Content);
        Assert.Contains('\a', result.Content);
        Assert.Contains('é', result.Content);
    }

    [Fact]
    public async Task CompleteAsync_LoneSurrogateEscape_CleanFailure()
    {
        // A lone (\ud800) surrogate escape is invalid when converted to a .NET string:
        // must surface as a clean ProviderBadResponseException, not a crash.
        var body = "{\"choices\":[{\"message\":{\"content\":\"lone:\\ud800\"},\"finish_reason\":\"stop\"}]}";

        var handler = new MockHandler((_, _) => Task.FromResult(JsonBody(body)));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(DefaultRequest(), CancellationToken.None));
    }

    [Fact]
    public async Task CompleteAsync_ErrorBodyContainingFakeSecret_ScrubbedInException()
    {
        const string fakeSecret = "sk-abc123def456ghi789jkl012"; // fake, matches sk-<20+ alnum> pattern
        var errorBody = "{\"error\":{\"message\":\"Invalid API key: " + fakeSecret + "\",\"auth_header\":\"" +
            "Authorization: Bearer bearer-token-abcdef123456\"}}";

        var handler = new MockHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(errorBody, Encoding.UTF8, "application/json")
            }));
        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(DefaultRequest(), CancellationToken.None));

        Assert.DoesNotContain(fakeSecret, ex.Message);
        Assert.Contains("<scrubbed>", ex.Message);
        Assert.DoesNotContain("bearer-token-abcdef123456", ex.Message);
    }

    [Fact]
    public void ProviderBadResponseException_Create_WithSecretInErrorBody_ScrubsIt()
    {
        const string fakeSecret = "sk-ZZZ11122233344455566";
        // NOTE (documented limitation, not changed here): SecretScrubber only scrubs
        // key=value pairs at the string start or after '?'/'&' — mid-sentence
        // "api_key=..." is NOT scrubbed. This test uses scrub-able placements.
        var ex = ProviderBadResponseException.Create(HttpStatusCode.Unauthorized, "http://localhost:1234",
            "{\"error\":\"Invalid key " + fakeSecret + " for &api_key=plaintext-value&password=hunter2\"}");

        Assert.DoesNotContain(fakeSecret, ex.Message);
        Assert.DoesNotContain("plaintext-value", ex.Message);
        Assert.DoesNotContain("hunter2", ex.Message);
        Assert.Contains("<scrubbed>", ex.Message);
    }
}
