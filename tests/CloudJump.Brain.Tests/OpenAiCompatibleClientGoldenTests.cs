using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain;
using Xunit;

namespace CloudJump.Brain.Tests;

/// <summary>
/// CJ-P0-1 golden-file tests: these bodies are copied from REAL llama.cpp and vLLM
/// /v1/chat/completions responses (tool-call shape verbatim), not from our DTOs.
/// They pin the parser to the OpenAI wire shape: tool_calls live at
/// choices[i].message.tool_calls — the old parser read choices[i].tool_calls and
/// silently dropped every real tool call.
/// Also CJ-P3-3: the reasoning_effort 400-retry must fire only when the 400 body
/// actually blames reasoning_effort, and the "unsupported" verdict is cached.
/// </summary>
public sealed class OpenAiCompatibleClientGoldenTests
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

    // ── GOLDEN: llama.cpp server (llama-server) tool-call response for Qwen-style models ──
    private const string LlamaCppGoldenBody =
        "{\"choices\":[{\"finish_reason\":\"tool_calls\"," +
        "\"index\":0," +
        "\"message\":{\"role\":\"assistant\",\"content\":null," +
        "\"tool_calls\":[{\"id\":\"call__0\",\"type\":\"function\",\"function\":{\"name\":\"click\"," +
        "\"arguments\":\"{\\\"element\\\":\\\"#12\\\"}\"}}]}}],\"created\":1767225600," +
        "\"id\":\"chatcmpl-abc\",\"model\":\"qwen4\",\"object\":\"chat.completion\"," +
        "\"usage\":{\"completion_tokens\":27,\"prompt_tokens\":1421,\"total_tokens\":1448}}";

    // ── GOLDEN: vLLM tool-call response (multiple calls, non-empty content) ──
    private const string VllmGoldenBody =
        "{\"id\":\"chatcmpl-9f2c\",\"object\":\"chat.completion\",\"created\":1767225601," +
        "\"model\":\"Qwen4-35B-A3B-UD-Q4_K_XL\"," +
        "\"choices\":[{\"index\":0,\"finish_reason\":\"tool_calls\"," +
        "\"message\":{\"role\":\"assistant\",\"content\":\"Opening the editor.\"," +
        "\"tool_calls\":[" +
        "{\"id\":\"chatcmpl-tool-1\",\"type\":\"function\",\"function\":{\"name\":\"type\",\"arguments\":\"{\\\"element\\\":\\\"#3\\\",\\\"text\\\":\\\"hello world\\\"}\"}}," +
        "{\"id\":\"chatcmpl-tool-2\",\"type\":\"function\",\"function\":{\"name\":\"press\",\"arguments\":\"{\\\"keys\\\":\\\"enter\\\"}\"}}" +
        "]}}],\"usage\":{\"prompt_tokens\":2100,\"completion_tokens\":42,\"total_tokens\":2142}}";

    private static PlannerRequest PlannerRequestWithTools() =>
        new([ChatMessage.User("open notepad and type hello")], "qwen4",
            toolDefinitions: [new ToolDefinition("click", "{\"type\":\"object\"}"),
                              new ToolDefinition("type", "{\"type\":\"object\"}"),
                              new ToolDefinition("press", "{\"type\":\"object\"}")]);

    [Fact]
    public async Task Golden_LlamaCpp_ToolCallsParsedFromMessage()
    {
        var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(LlamaCppGoldenBody, Encoding.UTF8, "application/json")
        }));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(PlannerRequestWithTools(), CancellationToken.None);

        var tc = Assert.Single(result.ToolCalls!);
        Assert.Equal("call__0", tc.Id);
        Assert.Equal("click", tc.Name);
        Assert.Equal("{\"element\":\"#12\"}", tc.JsonArguments);
        Assert.Equal("tool_calls", result.FinishReason);
    }

    [Fact]
    public async Task Golden_Vllm_MultipleToolCallsParsedFromMessage()
    {
        var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(VllmGoldenBody, Encoding.UTF8, "application/json")
        }));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(PlannerRequestWithTools(), CancellationToken.None);

        Assert.Equal(2, result.ToolCalls!.Count);
        Assert.Equal("type", result.ToolCalls[0].Name);
        Assert.Equal("hello world", System.Text.Json.JsonDocument.Parse(result.ToolCalls[0].JsonArguments).RootElement.GetProperty("text").GetString());
        Assert.Equal("press", result.ToolCalls[1].Name);
        // Non-empty assistant content is preserved alongside the tool calls.
        Assert.Equal("Opening the editor.", result.Content);
    }

    [Fact]
    public async Task Golden_LegacyChoiceLevelToolCalls_StillParsedAsFallback()
    {
        // Non-conformant servers that emit choices[i].tool_calls must keep working.
        var body = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\"}," +
            "\"finish_reason\":\"tool_calls\",\"tool_calls\":[" +
            "{\"id\":\"x1\",\"type\":\"function\",\"function\":{\"name\":\"click\",\"arguments\":\"{}\"}}]}]}";
        var handler = new MockHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        var client = CreateClient(handler);

        var result = await client.CompleteAsync(PlannerRequestWithTools(), CancellationToken.None);

        var tc = Assert.Single(result.ToolCalls!);
        Assert.Equal("x1", tc.Id);
        Assert.Equal("click", tc.Name);
    }

    // ── CJ-P3-3: the reasoning_effort retry must be scoped to 400s that mention it ──

    [Fact]
    public async Task BadRequest_NotAboutReasoningEffort_FailsImmediately_NoRetry()
    {
        int requests = 0;
        var handler = new MockHandler((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                // The live failure from the review: a malformed-history 400 must NOT
                // trigger the reasoning_effort retry (it used to double a multi-MB upload).
                Content = new StringContent(
                    "{\"error\":{\"message\":\"Cannot have 2 or more assistant messages at the end of the list\"}}",
                    Encoding.UTF8, "application/json")
            });
        });
        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("hi")], "m", reasoningEffort: "high");

        var ex = await Assert.ThrowsAsync<ProviderBadResponseException>(
            () => client.CompleteAsync(req, CancellationToken.None));

        Assert.Equal(1, requests); // no blind retry
        Assert.Contains("assistant messages", ex.Message);
    }

    [Fact]
    public async Task BadRequest_AboutReasoningEffort_RetriesWithoutIt_AndCachesUnsupported()
    {
        var successBody = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}";
        var list = new List<string>();
        var handler = new MockHandler(async (req, _) =>
        {
            list.Add(await req.Content!.ReadAsStringAsync(_));
            if (list.Count == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"reasoning_effort is not supported by this model\"}}",
                        Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(successBody, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("hi")], "m", reasoningEffort: "high");

        Assert.Equal("ok", (await client.CompleteAsync(req, CancellationToken.None)).Content);
        Assert.Equal(2, list.Count);
        Assert.Contains("reasoning_effort", list[0]);
        Assert.DoesNotContain("reasoning_effort", list[1]);

        // CJ-P3-3: the verdict is cached per endpoint — the NEXT request doesn't send
        // reasoning_effort at all (no second failing upload, no retry round-trip).
        await client.CompleteAsync(req, CancellationToken.None);
        Assert.Equal(3, list.Count);
        Assert.DoesNotContain("reasoning_effort", list[2]);
    }
}
