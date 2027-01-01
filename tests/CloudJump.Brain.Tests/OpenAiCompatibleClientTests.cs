using System.Net;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CloudJump.Brain;
using Xunit;

namespace CloudJump.Brain.Tests;

public sealed class OpenAiCompatibleClientTests
{
    private static OpenAiCompatibleClient CreateClient(HttpMessageHandler handler, string baseUrl = "http://localhost:1234", int timeoutSeconds = 10)
    {
        var options = new OpenAiCompatibleClientOptions
        {
            BaseUrl = baseUrl,
            DefaultTimeoutSeconds = timeoutSeconds
        };
        var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        return new OpenAiCompatibleClient(options, httpClient);
    }

    [Fact]
    public async Task CompleteAsync_HappyPath_ReturnsPlannerResponse()
    {
        var responseJson = JsonSerializer.Serialize(new ChatCompletionResponse
        {
            Object = "chat.completion",
            Model = "test-model",
            Choices = new List<ChatCompletionChoice>
            {
                new()
                {
                    Index = 0,
                    Message = new WireMessage { Role = "assistant", Content = "Hello, world!" },
                    FinishReason = "stop"
                }
            },
            Usage = new ChatCompletionUsage { PromptTokens = 10, CompletionTokens = 20 }
        });

        var handler = new MockHandler(async (req, ct) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("http://localhost:1234/v1/chat/completions", req.RequestUri!.ToString());
            Assert.Equal("application/json", req.Content!.Headers.ContentType!.MediaType);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.Equal("Hello, world!", result.Content);
        Assert.Null(result.ToolCalls);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(10, result.Usage.PromptTokens);
        Assert.Equal(20, result.Usage.CompletionTokens);
    }

    [Fact]
    public async Task CompleteAsync_WithToolDefinitions_SerializesToolsCorrectly()
    {
        var responseJson = JsonSerializer.Serialize(new ChatCompletionResponse
        {
            Object = "chat.completion",
            Model = "test-model",
            Choices = new List<ChatCompletionChoice>
            {
                new()
                {
                    Index = 0,
                    // CJ-P0-1: real servers put tool_calls INSIDE choices[i].message.
                    Message = new WireMessage
                    {
                        Role = "assistant",
                        Content = "",
                        ToolCalls = new List<WireToolCall>
                        {
                            new()
                            {
                                Id = "call-123",
                                Type = "function",
                                Function = new WireFunctionCall { Name = "get_weather", Arguments = "{\"location\":\"Tokyo\"}" }
                            }
                        }
                    },
                    FinishReason = "tool_calls"
                }
            },
            Usage = new ChatCompletionUsage { PromptTokens = 15, CompletionTokens = 5 }
        });

        string? capturedBody = null;
        var handler = new MockHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var toolDef = new ToolDefinition("get_weather", "{\"type\":\"object\",\"properties\":{\"location\":{\"type\":\"string\"}}}");
        var req = new PlannerRequest([ChatMessage.User("Weather?")], "test-model", toolDefinitions: [toolDef]);

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.Contains("get_weather", capturedBody);
        Assert.Contains("location", capturedBody);
        Assert.Single(result.ToolCalls!);
        Assert.Equal("call-123", result.ToolCalls![0].Id);
        Assert.Equal("get_weather", result.ToolCalls![0].Name);
        Assert.Equal("{\"location\":\"Tokyo\"}", result.ToolCalls![0].JsonArguments);
    }

    [Fact]
    public async Task CompleteAsync_WithReasoningEffort_SendsIt()
    {
        var responseJson = JsonSerializer.Serialize(new ChatCompletionResponse
        {
            Object = "chat.completion",
            Model = "test-model",
            Choices = new List<ChatCompletionChoice>
            {
                new()
                {
                    Index = 0,
                    Message = new WireMessage { Role = "assistant", Content = "Reasoned response" },
                    FinishReason = "stop"
                }
            },
            Usage = new ChatCompletionUsage { PromptTokens = 20, CompletionTokens = 30 }
        });

        string? capturedBody = null;
        var handler = new MockHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Think hard")], "test-model", reasoningEffort: "high");

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.Contains("reasoning_effort", capturedBody);
        Assert.Contains("high", capturedBody);
        Assert.Equal("Reasoned response", result.Content);
    }

    [Fact]
    public async Task CompleteAsync_400WithReasoningEffort_RetriesWithoutIt_Succeeds()
    {
        var successJson = JsonSerializer.Serialize(new ChatCompletionResponse
        {
            Object = "chat.completion",
            Model = "test-model",
            Choices = new List<ChatCompletionChoice>
            {
                new()
                {
                    Index = 0,
                    Message = new WireMessage { Role = "assistant", Content = "Retry worked" },
                    FinishReason = "stop"
                }
            },
            Usage = new ChatCompletionUsage { PromptTokens = 10, CompletionTokens = 10 }
        });

        int attempt = 0;
        var handler = new MockHandler(async (req, ct) =>
        {
            attempt++;
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (attempt == 1)
            {
                // First attempt fails with 400
                Assert.Contains("reasoning_effort", body);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"reasoning_effort not supported\"}", Encoding.UTF8, "application/json")
                };
            }
            // Second attempt should not have reasoning_effort
            Assert.DoesNotContain("reasoning_effort", body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(successJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Think")], "test-model", reasoningEffort: "medium");

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.Equal(2, attempt);
        Assert.Equal("Retry worked", result.Content);
    }

    // GEM-P1-1 fix 1: the 400 retry must preserve every field of the original request
    // (Model, Messages, Tools, ResponseFormat, Temperature, MaxTokens) except reasoning_effort.
    [Fact]
    public async Task CompleteAsync_400Retry_PreservesToolsAndOtherFields()
    {
        var successJson = JsonSerializer.Serialize(new ChatCompletionResponse
        {
            Object = "chat.completion",
            Model = "test-model",
            Choices = new List<ChatCompletionChoice>
            {
                new()
                {
                    Index = 0,
                    Message = new WireMessage { Role = "assistant", Content = "Retry worked" },
                    FinishReason = "stop"
                }
            },
            Usage = new ChatCompletionUsage { PromptTokens = 10, CompletionTokens = 10 }
        });

        int attempt = 0;
        var handler = new MockHandler(async (req, ct) =>
        {
            attempt++;
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (attempt == 1)
            {
                Assert.Contains("reasoning_effort", body);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"reasoning_effort not supported\"}", Encoding.UTF8, "application/json")
                };
            }
            // Retry request must still carry the tool schema and the response_format,
            // while reasoning_effort is gone.
            Assert.DoesNotContain("reasoning_effort", body);
            Assert.Contains("\"tools\"", body);
            Assert.Contains("get_weather", body);
            Assert.Contains("\"response_format\"", body);
            Assert.Contains("temperature", body);
            Assert.Contains("max_tokens", body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(successJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var toolDef = new ToolDefinition("get_weather", "{\"type\":\"object\",\"properties\":{\"location\":{\"type\":\"string\"}}}");
        var req = new PlannerRequest([ChatMessage.User("Think")], "test-model",
            reasoningEffort: "medium", toolDefinitions: [toolDef], jsonSchema: "{\"type\":\"object\"}");

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.Equal(2, attempt);
        Assert.Equal("Retry worked", result.Content);
    }

    [Fact]
    public async Task CompleteAsync_400WithoutReasoningEffort_ThrowsProviderBadResponseException()
    {
        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":\"invalid model\"}", Encoding.UTF8, "application/json")
            });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderBadResponseException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("400", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_500_ThrowsProviderBadResponseException()
    {
        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{\"error\":\"server error\"}", Encoding.UTF8, "application/json")
            });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderBadResponseException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Contains("500", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_Timeout_ThrowsProviderUnreachableException()
    {
        var handler = new MockHandler(async (req, ct) =>
        {
            await Task.Delay(5000, ct); // Longer than client timeout
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        // Use 1 second timeout to trigger the timeout
        var client = CreateClient(handler, timeoutSeconds: 1);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderUnreachableException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.Contains("timeout", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompleteAsync_NetworkError_ThrowsProviderUnreachableException()
    {
        var handler = new MockHandler(async (req, ct) => throw new HttpRequestException("Connection refused"));

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderUnreachableException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.Contains("unreachable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── CR-V2 F8: body-read failures must reach the catch filters, not escape as AggregateException ──

    [Fact]
    public async Task CompleteAsync_BodyReadCanceled_ThrowsProviderUnreachableNotAggregateException()
    {
        // Simulate a timeout DURING response-body read: the content stream faults with a
        // TaskCanceledException (what HttpClient raises on a read timeout). Pre-F8,
        // `.Result` wrapped it in AggregateException, which escaped the catch filters and
        // surfaced as a raw AggregateException. Post-fix the read is async and the fault
        // reaches `catch (TaskCanceledException)` and maps to ProviderUnreachableException.
        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ThrowingReadContent(new TaskCanceledException("timeout during body read"))
            });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderUnreachableException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.Contains("timeout", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsNotType<AggregateException>(ex);
    }

    [Fact]
    public async Task CompleteAsync_BodyReadNetworkError_ThrowsProviderUnreachableNotAggregateException()
    {
        // Same mechanism with a connection-level fault: HttpRequestException raised while
        // reading the body must be caught by `catch (HttpRequestException)`, not wrapped.
        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ThrowingReadContent(new HttpRequestException("connection reset during body read"))
            });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderUnreachableException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.Contains("unreachable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompleteAsync_ScrubsSecretsFromErrorMessage()
    {
        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":\"Invalid API key: sk-secretkey12345678901234567890\"}", Encoding.UTF8, "application/json")
            });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hi")], "test-model");

        var ex = await Assert.ThrowsAsync<ProviderBadResponseException>(() => client.CompleteAsync(req, CancellationToken.None));

        Assert.DoesNotContain("sk-secretkey", ex.Message);
        Assert.Contains("<scrubbed>", ex.Message);
    }

    [Fact]
    public async Task ProbeAsync_Success_ReturnsCapabilities()
    {
        var modelsJson = JsonSerializer.Serialize(new ModelsResponse
        {
            Object = "list",
            Data = new List<ModelInfo>
            {
                new() { Id = "qwen4", Object = "model", OwnedBy = "qwen" }
            }
        });

        var handler = new MockHandler(async (req, ct) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("http://localhost:1234/v1/models", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);

        var caps = await client.ProbeAsync(CancellationToken.None);

        Assert.True(caps.SupportsTools);
        Assert.True(caps.SupportsVision);
        Assert.Equal(131072, caps.ContextWindow);
    }

    // ── CR-V2 F4: capability resolution must work for real (non-alias) model IDs ──

    [Fact]
    public async Task ProbeAsync_RealWorldModelId_ReportsFamilyCapabilities()
    {
        // Real provider deployments serve full model IDs, not aliases. Pre-F4 the exact-ID
        // hash sets never matched, so capable models were reported as tools=false /
        // vision=false / contextWindow=null.
        var modelsJson = JsonSerializer.Serialize(new ModelsResponse
        {
            Object = "list",
            Data = new List<ModelInfo>
            {
                new() { Id = "Qwen4-35B-A3B-UD-Q4_K_XL", Object = "model", OwnedBy = "local" }
            }
        });

        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
            });

        var client = CreateClient(handler);

        var caps = await client.ProbeAsync(CancellationToken.None);

        Assert.True(caps.SupportsTools);
        Assert.True(caps.SupportsVision);
        Assert.Equal(131072, caps.ContextWindow); // qwen4 family prefix (longest match)
    }

    [Fact]
    public async Task ProbeAsync_SuffixedModelId_UsesAnchoredContextHint()
    {
        // "llama-3.1-8b-128k" — the context hint must come from the END-of-ID "-128k"
        // suffix. The old unanchored regex matched the first digit run anywhere in the ID
        // (it reported "qwen4" itself as a 4-token window).
        var modelsJson = JsonSerializer.Serialize(new ModelsResponse
        {
            Object = "list",
            Data = new List<ModelInfo>
            {
                new() { Id = "llama-3.1-8b-128k", Object = "model", OwnedBy = "local" }
            }
        });

        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
            });

        var client = CreateClient(handler);

        var caps = await client.ProbeAsync(CancellationToken.None);

        Assert.True(caps.SupportsTools);   // "llama" family prefix
        Assert.False(caps.SupportsVision); // not a vision family
        Assert.Equal(128000, caps.ContextWindow); // "-128k" suffix hint
    }

    [Fact]
    public async Task ProbeAsync_UnknownModelId_FallsBackToDefaultContextWindow()
    {
        // Unknown family: tools/vision stay false, but contextWindow must not be null —
        // callers used to receive null and fall back to unsafe guesses.
        var modelsJson = JsonSerializer.Serialize(new ModelsResponse
        {
            Object = "list",
            Data = new List<ModelInfo>
            {
                new() { Id = "totally-unknown-model", Object = "model", OwnedBy = "local" }
            }
        });

        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
            });

        var client = CreateClient(handler);

        var caps = await client.ProbeAsync(CancellationToken.None);

        Assert.False(caps.SupportsTools);
        Assert.False(caps.SupportsVision);
        Assert.Equal(32768, caps.ContextWindow); // conservative default
    }

    [Fact]
    public async Task ProbeAsync_Unreachable_ThrowsProviderUnreachableException()
    {
        var handler = new MockHandler(async (req, ct) => throw new HttpRequestException("DNS failure"));

        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<ProviderUnreachableException>(() => client.ProbeAsync(CancellationToken.None));

        Assert.Contains("unreachable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_NonSuccessStatus_FallsBackToDefaultCapabilities()
    {
        var handler = new MockHandler(async (req, ct) =>
            new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("Not found", Encoding.UTF8, "text/plain")
            });

        var client = CreateClient(handler);

        var caps = await client.ProbeAsync(CancellationToken.None);

        Assert.False(caps.SupportsTools);
        Assert.False(caps.SupportsVision);
        Assert.Null(caps.ContextWindow);
    }

    // FIX #2: Test that ImageDataUri is serialized in OpenAI vision format
    // When ImageDataUri is present, content should be an array with text and image_url parts
    [Fact]
    public async Task CompleteAsync_WithImageDataUri_SerializesVisionFormat()
    {
        string? capturedBody = null;
        var handler = new MockHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var responseJson = JsonSerializer.Serialize(new ChatCompletionResponse
            {
                Object = "chat.completion",
                Model = "test-model",
                Choices = new List<ChatCompletionChoice>
                {
                    new()
                    {
                        Index = 0,
                        Message = new WireMessage { Role = "assistant", Content = "I see the image!" },
                        FinishReason = "stop"
                    }
                },
                Usage = new ChatCompletionUsage { PromptTokens = 10, CompletionTokens = 5 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var imageDataUri = "data:image/png;base64,abc123imaginaryframe";
        var req = new PlannerRequest([ChatMessage.User("What do you see?", imageDataUri)], "test-model");

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.NotNull(capturedBody);

        // Verify the content is serialized as an array (not a string)
        Assert.Contains("\"content\":[", capturedBody);
        Assert.Contains("\"type\":\"text\"", capturedBody);
        Assert.Contains("\"type\":\"image_url\"", capturedBody);
        Assert.Contains($"\"url\":\"{imageDataUri}\"", capturedBody);
        Assert.Contains("What do you see?", capturedBody);

        // Verify the response was parsed correctly
        Assert.Equal("I see the image!", result.Content);
    }

    // FIX #2: Test that text-only messages (no ImageDataUri) serialize content as string (preserving byte-identical behavior)
    [Fact]
    public async Task CompleteAsync_WithoutImageDataUri_SerializesAsString()
    {
        string? capturedBody = null;
        var handler = new MockHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var responseJson = JsonSerializer.Serialize(new ChatCompletionResponse
            {
                Object = "chat.completion",
                Model = "test-model",
                Choices = new List<ChatCompletionChoice>
                {
                    new()
                    {
                        Index = 0,
                        Message = new WireMessage { Role = "assistant", Content = "Hello!" },
                        FinishReason = "stop"
                    }
                },
                Usage = new ChatCompletionUsage { PromptTokens = 5, CompletionTokens = 5 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var req = new PlannerRequest([ChatMessage.User("Hello world")], "test-model");

        var result = await client.CompleteAsync(req, CancellationToken.None);

        Assert.NotNull(capturedBody);

        // Verify the content is serialized as a string (not an array)
        Assert.Contains("\"content\":\"Hello world\"", capturedBody);
        Assert.DoesNotContain("\"content\":[", capturedBody);

        // Verify the response was parsed correctly
        Assert.Equal("Hello!", result.Content);
    }

    [Fact]
    public async Task BuildUrl_HandlesVariousBaseUrls()
    {
        // Test URL building logic by checking requests go to correct URLs
        var testCases = new[]
        {
            ("http://localhost:1234", "http://localhost:1234/v1/chat/completions"),
            ("http://localhost:1234/", "http://localhost:1234/v1/chat/completions"),
            ("http://localhost:1234/v1", "http://localhost:1234/v1/chat/completions"),
            ("http://localhost:1234/v1/", "http://localhost:1234/v1/chat/completions"),
        };

        foreach (var (baseUrl, expected) in testCases)
        {
            var handler = new MockHandler(async (req, ct) =>
            {
                Assert.Equal(expected, req.RequestUri!.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new ChatCompletionResponse
                    {
                        Object = "chat.completion",
                        Choices = new List<ChatCompletionChoice> { new() { Message = new WireMessage { Content = "OK" } } }
                    }), Encoding.UTF8, "application/json")
                };
            });

            var client = CreateClient(handler, baseUrl);
            await client.CompleteAsync(new PlannerRequest([ChatMessage.User("Hi")], "m"), CancellationToken.None);
        }
    }
}

// Internal DTOs mirroring OpenAiCompatibleClient's wire format for test construction.
// These records use init-only properties with JsonPropertyName to serialize to snake_case.
internal record ChatCompletionResponse
{
    [JsonPropertyName("object")]
    public string Object { get; init; } = "chat.completion";

    [JsonPropertyName("model")]
    public string Model { get; init; } = "";

    [JsonPropertyName("choices")]
    public List<ChatCompletionChoice> Choices { get; init; } = new();

    [JsonPropertyName("usage")]
    public ChatCompletionUsage? Usage { get; init; }
}

internal record ChatCompletionChoice
{
    [JsonPropertyName("index")]
    public int Index { get; init; }

    [JsonPropertyName("message")]
    public WireMessage Message { get; init; } = new();

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; init; }

    [JsonPropertyName("tool_calls")]
    public List<WireToolCall>? ToolCalls { get; init; }
}

internal record WireMessage
{
    [JsonPropertyName("role")]
    public string Role { get; init; } = "assistant";

    [JsonPropertyName("content")]
    public object? Content { get; init; } = "";

    // CJ-P0-1: real servers nest tool_calls inside the message object.
    [JsonPropertyName("tool_calls")]
    public List<WireToolCall>? ToolCalls { get; init; }
}

internal record WireToolCall
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("type")]
    public string Type { get; init; } = "function";

    [JsonPropertyName("function")]
    public WireFunctionCall Function { get; init; } = new();
}

internal record WireFunctionCall
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("arguments")]
    public string Arguments { get; init; } = "";
}

internal record ChatCompletionUsage
{
    [JsonPropertyName("prompt_tokens")]
    public int PromptTokens { get; init; }

    [JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; init; }
}

internal record ModelsResponse
{
    public string Object { get; init; } = "list";
    public List<ModelInfo> Data { get; init; } = new();
}

internal record ModelInfo
{
    public string Id { get; init; } = "";
    public string Object { get; init; } = "model";
    public string OwnedBy { get; init; } = "";
}

// Mock HTTP handler for testing
internal sealed class MockHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public MockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return await _handler(request, cancellationToken);
    }
}

// Helper: CR-V2 F8 — response content whose serialization fails, simulating a failure
// DURING body read (the case `.Result` used to wrap in AggregateException). The pipe
// stream handed out by ReadAsStreamAsync faults on the first read with the original
// exception, which post-F8 propagates through `await DeserializeAsync(...)` into the
// catch filters instead of escaping as AggregateException.
internal sealed class ThrowingReadContent : HttpContent
{
    private readonly Exception _exception;

    public ThrowingReadContent(Exception exception) => _exception = exception;

    protected override Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context)
        => Task.FromException(_exception);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}