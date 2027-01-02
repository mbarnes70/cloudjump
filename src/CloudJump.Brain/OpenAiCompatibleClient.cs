/// <summary>
/// An OpenAI-compatible HTTP client for the ProviderLayer.
/// Communicates with any OpenAI-compatible endpoint (llama.cpp, vLLM, LM Studio, Ollama, Qwen4, etc.).
/// Uses System.Net.Http.Json — no SDKs required.
/// </summary>
namespace CloudJump.Brain;

using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Configuration for the OpenAiCompatibleClient.
/// </summary>
public class OpenAiCompatibleClientOptions
{
    /// <summary>The base URL of the provider (e.g. http://192.168.5.70:8096 or http://localhost:1234).</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The name of the environment variable containing the API key, or null if none (e.g. for LAN servers).</summary>
    public string? ApiKeyEnvironmentVariable { get; set; }

    /// <summary>Default timeout in seconds for HTTP requests.</summary>
    public int DefaultTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// CJ-P2-8: additional provider endpoints (absolute http(s) URLs) this
    /// client is allowed to talk to, on top of its own <see cref="BaseUrl"/>.
    /// The production HTTP pipeline enforces the EgressGuard provider
    /// allowlist (scheme+host+port) before every send, including redirects.
    /// Null/empty means "only the configured BaseUrl".
    /// </summary>
    public IList<string>? AdditionalAllowedEndpoints { get; set; }
}

/// <summary>
/// A request sent to the openai-compatible chat completions endpoint.
/// </summary>
internal class ChatCompletionRequest
{
    /// <summary>The model name.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>The messages, in OpenAI wire format.</summary>
    public List<WireMessage> Messages { get; set; } = new();

    /// <summary>Tool definitions in OpenAI wire format (null when the request has no tools).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<WireToolDefinition>? Tools { get; set; }

    /// <summary>Reasoning effort level: "none" (default), "low", "medium", "high". Snake_case on the wire; omitted when null (retry-without fallback).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("reasoning_effort")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningEffort { get; set; }

    /// <summary>OpenAI-style structured output constraint: {"type":"json_schema","json_schema":{...}}. Snake_case on the wire; omitted when null (free-form planning).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("response_format")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResponseFormatWire? ResponseFormat { get; set; }

    /// <summary>The temperature for sampling.</summary>
    public double Temperature { get; set; } = 0.7;

    /// <summary>Maximum number of tokens to generate. Snake_case on the wire.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("max_tokens")]
    public int MaxTokens { get; set; } = 4096;
}

/// <summary>
/// A chat message in OpenAI wire format (role is a lowercase string, not the enum).
/// </summary>
internal class WireMessage
{
    /// <summary>One of "system", "user", "assistant", "tool".</summary>
    public string Role { get; set; } = "user";

    /// <summary>
    /// The message content. For text-only messages, this is a JSON string.
    /// For vision-enabled messages (with ImageDataUri), this is serialized as a JSON array
    /// of content parts: [{"type":"text","text":...},{"type":"image_url","image_url":{"url":...}}].
    /// </summary>
    public JsonNode? Content { get; set; }

    /// <summary>
    /// CJ-P0-2: tool calls carried by an ASSISTANT message (OpenAI tool protocol).
    /// Serialized as message.tool_calls; omitted when null.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("tool_calls")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<WireToolCall>? ToolCalls { get; set; }

    /// <summary>
    /// CJ-P0-2: the tool_call_id a TOOL result message answers (OpenAI tool
    /// protocol). Serialized as message.tool_call_id; omitted when null.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("tool_call_id")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; set; }
}

/// <summary>
/// A tool definition in OpenAI wire format: {"type":"function","function":{"name":...,"parameters":...}}.
/// </summary>
internal class WireToolDefinition
{
    /// <summary>Always "function".</summary>
    public string Type { get; set; } = "function";

    /// <summary>The function spec.</summary>
    public WireFunctionSpec Function { get; set; } = new();
}

/// <summary>
/// The function part of a wire tool definition.
/// </summary>
internal class WireFunctionSpec
{
    /// <summary>The tool name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The JSON schema of the tool's parameters (raw JSON node).</summary>
    public JsonNode? Parameters { get; set; }
}

/// <summary>
/// A response format constraint in OpenAI wire format: {"type":"json_schema","json_schema":{...}}.
/// </summary>
internal class ResponseFormatWire
{
    /// <summary>Always "json_schema" in this implementation.</summary>
    public string Type { get; set; } = "json_schema";

    /// <summary>The JSON schema (raw JSON node) the response content must conform to.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("json_schema")]
    public JsonNode? JsonSchema { get; set; }
}

/// <summary>
/// A choice returned by the chat completions endpoint.
/// </summary>
internal class ChatCompletionChoice
{
    /// <summary>The index of the choice.</summary>
    public int Index { get; set; }

    /// <summary>The message produced by the model.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("message")]
    public WireMessage Message { get; set; } = new();

    /// <summary>The finish reason.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }

    /// <summary>
    /// CJ-P0-1: DEPRECATED fallback. The OpenAI spec (and llama.cpp, vLLM, LM Studio,
    /// Ollama) put tool calls at choices[i].message.tool_calls — read that first. This
    /// choice-level property only supports non-conformant servers that emit it here.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("tool_calls")]
    public List<WireToolCall>? ToolCalls { get; set; }
}

/// <summary>
/// A tool call returned by the chat completions endpoint (nested function object).
/// </summary>
internal class WireToolCall
{
    /// <summary>The ID of the tool call.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The type of the tool call ("function").</summary>
    public string Type { get; set; } = "function";

    /// <summary>The function name + arguments.</summary>
    public WireFunctionCall Function { get; set; } = new();
}

/// <summary>
/// The function payload of a wire tool call.
/// </summary>
internal class WireFunctionCall
{
    /// <summary>The name of the function.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The JSON arguments (string, per OpenAI spec).</summary>
    public string Arguments { get; set; } = string.Empty;
}

/// <summary>
/// The response from the chat completions endpoint.
/// </summary>
internal class ChatCompletionResponse
{
    /// <summary>The object type.</summary>
    public string Object { get; set; } = "chat.completion";

    /// <summary>The model that generated the response.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>The choices (API returns an array).</summary>
    public List<ChatCompletionChoice> Choices { get; set; } = new();

    /// <summary>Usage statistics.</summary>
    public ChatCompletionUsage? Usage { get; set; }
}

/// <summary>
/// Usage statistics from the chat completions response.
/// </summary>
internal class ChatCompletionUsage
{
    /// <summary>Prompt tokens.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("prompt_tokens")]
    public int PromptTokens { get; set; }

    /// <summary>Completion tokens.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; set; }
}

/// <summary>
/// An OpenAI-compatible chat completions client.
/// </summary>
public class OpenAiCompatibleClient
{
    /// <summary>
    /// CJ-P3-1: shared serializer options. JsonSerializerOptions caches its
    /// metadata per instance, so allocating one per request rebuilt the whole
    /// cache every call. These are immutable once created and safe to share.
    /// </summary>
    private static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>CJ-P3-1: shared case-insensitive deserializer options (see above).</summary>
    private static readonly JsonSerializerOptions CaseInsensitiveOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;

    /// <summary>
    /// CJ-P2-8: the production handler pipeline (EgressGuard delegating handler
    /// over a no-auto-redirect HttpClientHandler). Null when a test HttpClient
    /// was injected via the internal ctor. Internal for tests.
    /// </summary>
    internal HttpMessageHandler? ProductionPipeline { get; }
    private readonly string? _apiKey;
    private readonly int _defaultTimeoutSeconds;

    /// <summary>
    /// CJ-P3-3: when a 400 proves this endpoint rejects reasoning_effort, remember it so
    /// later requests don't send it at all (and don't burn a second multi-MB upload on
    /// every call). One client instance == one endpoint.
    /// </summary>
    private bool _reasoningEffortUnsupported;

    /// <summary>
    /// Creates a new OpenAiCompatibleClient.
    /// </summary>
    /// <param name="options">Configuration options.</param>
    public OpenAiCompatibleClient(OpenAiCompatibleClientOptions options)
        : this(options, httpClient: null)
    {
    }

    /// <summary>
    /// Creates a new OpenAiCompatibleClient with a custom HttpClient for testing.
    /// </summary>
    /// <param name="options">Configuration options.</param>
    /// <param name="httpClient">Custom HttpClient for testing; if null, a default HttpClient is created.</param>
    internal OpenAiCompatibleClient(OpenAiCompatibleClientOptions options, HttpClient? httpClient = null)
    {
        _baseUrl = options.BaseUrl ?? throw new ArgumentNullException(nameof(options.BaseUrl));
        _apiKey = options.ApiKeyEnvironmentVariable != null
            ? Environment.GetEnvironmentVariable(options.ApiKeyEnvironmentVariable)
            : null;

        _defaultTimeoutSeconds = options.DefaultTimeoutSeconds;

        // CJ-P2-8: the production pipeline enforces the EgressGuard provider
        // allowlist before every send (including redirects; automatic
        // redirects are disabled and verified manually instead). The internal
        // test seam (httpClient != null) stays exactly as it was.
        ProductionPipeline = httpClient is null
            ? EgressGuardDelegatingHandler.TryCreateGuard(
                    _baseUrl, options.AdditionalAllowedEndpoints) is { } guard
                ? new EgressGuardDelegatingHandler(guard)
                    { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } }
                : (HttpMessageHandler)new HttpClientHandler { AllowAutoRedirect = false }
            : null;

        _httpClient = httpClient ?? new HttpClient(ProductionPipeline!, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(_defaultTimeoutSeconds)
        };
    }

    /// <summary>
    /// CJ-P3-2: sets the Authorization header on the per-request HttpRequestMessage
    /// instead of <c>_httpClient.DefaultRequestHeaders</c>, which mutates an injected
    /// shared client (cross-request header bleed, and throws if called twice on the
    /// same instance).
    /// </summary>
    private void AddAuth(HttpRequestMessage request)
    {
        if (!string.IsNullOrEmpty(_apiKey))
        {
            request.Headers.Add("Authorization", $"Bearer {_apiKey}");
        }
    }

    /// <summary>
    /// Sends a chat completion request to the provider.
    /// </summary>
    /// <param name="req">The planner request containing messages and options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The planner response.</returns>
    /// <exception cref="ProviderUnreachableException">When the server is unreachable or times out.</exception>
    /// <exception cref="ProviderBadResponseException">When the server returns an error status.</exception>
    /// <exception cref="ModelNotAvailableException">When the requested model is not available.</exception>
    public async Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var requestUrl = BuildUrl("/chat/completions");

        // Build the request body - FIX #2: Serialize ImageDataUri in OpenAI vision format
        var chatRequest = new ChatCompletionRequest
        {
            Model = req.Model,
            Messages = req.Messages.Select(MessageToWireMessage).ToList(),
            Temperature = req.Temperature,
            MaxTokens = req.MaxTokens
        };

        // Attach tool definitions when the planner provided any
        if (req.ToolDefinitions is { Count: > 0 })
        {
            chatRequest.Tools = req.ToolDefinitions
                .Select(td => new WireToolDefinition
                {
                    Function = new WireFunctionSpec
                    {
                        Name = td.Name,
                        Parameters = JsonNode.Parse(td.JsonSchema)
                    }
                })
                .ToList();
        }

        // Add reasoning_effort if specified (Qwen4/llama.cpp accept it).
        // CJ-P3-3: skip entirely once this endpoint has proven it rejects the field.
        if (!string.IsNullOrEmpty(req.ReasoningEffort) && !_reasoningEffortUnsupported)
        {
            chatRequest.ReasoningEffort = req.ReasoningEffort;
        }

        // Attach response_format when a JSON schema constraint was requested (decider layer)
        if (!string.IsNullOrEmpty(req.JsonSchema))
        {
            chatRequest.ResponseFormat = new ResponseFormatWire
            {
                JsonSchema = JsonNode.Parse(req.JsonSchema)
            };
        }

        // First attempt: send with reasoning_effort if specified
        try
        {
            var bodyJson = JsonSerializer.Serialize(chatRequest, CamelCaseOptions);

            using var content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            // CJ-P3-2: per-request Authorization + response disposal.
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl) { Content = content };
            AddAuth(request);
            using var response = await _httpClient.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                // CJ-P3-3: retry WITHOUT reasoning_effort only when the 400 actually
                // blames reasoning_effort. A 400 about context overflow, malformed
                // messages, bad model names, etc. is not fixable by dropping the field —
                // blind-retrying used to double the upload and fail again. The
                // "unsupported" verdict is cached per endpoint.
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest &&
                    !string.IsNullOrEmpty(chatRequest.ReasoningEffort))
                {
                    var errorBody = await response.Content.ReadAsStringAsync(ct);

                    if (!errorBody.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase))
                    {
                        throw ProviderBadResponseException.Create(response.StatusCode, _baseUrl, errorBody);
                    }

                    _reasoningEffortUnsupported = true;

                    // Retry without reasoning_effort — preserve EVERY other field of the
                    // original request (Model, Messages, Tools, ResponseFormat, Temperature,
                    // MaxTokens). Only ReasoningEffort is dropped.
                    var retryRequest = new ChatCompletionRequest
                    {
                        Model = chatRequest.Model,
                        Messages = chatRequest.Messages,
                        Tools = chatRequest.Tools,
                        Temperature = chatRequest.Temperature,
                        MaxTokens = chatRequest.MaxTokens,
                        ResponseFormat = chatRequest.ResponseFormat
                        // No ReasoningEffort field
                    };

                    var retryBodyJson = JsonSerializer.Serialize(retryRequest, CamelCaseOptions);
                    using var retryContent = new StringContent(retryBodyJson, Encoding.UTF8, "application/json");

                    using var retryRequestMsg = new HttpRequestMessage(HttpMethod.Post, requestUrl) { Content = retryContent };
                    AddAuth(retryRequestMsg);
                    using var retryResponse = await _httpClient.SendAsync(retryRequestMsg, ct);

                    if (!retryResponse.IsSuccessStatusCode)
                    {
                        throw ProviderBadResponseException.Create(retryResponse.StatusCode, _baseUrl,
                            await retryResponse.Content.ReadAsStringAsync(ct));
                    }

                    return await ReadPlannerResponseAsync(retryResponse, _baseUrl);
                }

                throw ProviderBadResponseException.Create(response.StatusCode, _baseUrl,
                    await response.Content.ReadAsStringAsync(ct));
            }

            return await ReadPlannerResponseAsync(response, _baseUrl);
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested == false)
        {
            throw new ProviderUnreachableException(_baseUrl, $"Provider at {_baseUrl} did not respond within the timeout period.", null);
        }
        catch (HttpRequestException) when (ct.IsCancellationRequested == false)
        {
            throw new ProviderUnreachableException(_baseUrl, $"Provider at {_baseUrl} is unreachable.", null);
        }
    }

    /// <summary>
    /// Converts a ChatMessage to a WireMessage for OpenAI API transport.
    /// FIX #2: When ImageDataUri is present, serializes content as a JSON array
    /// with both text and image_url parts (OpenAI vision format).
    /// </summary>
    private static WireMessage MessageToWireMessage(ChatMessage msg)
    {
        var wireMsg = new WireMessage { Role = RoleToString(msg.Role) };

        if (!string.IsNullOrEmpty(msg.ImageDataUri))
        {
            // Vision format: content as array with text and image_url parts
            var contentArray = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = msg.Content
                },
                new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject
                    {
                        ["url"] = msg.ImageDataUri
                    }
                }
            };
            wireMsg.Content = contentArray;
        }
        else
        {
            // Text-only format: content as a JSON string (byte-identical to before)
            wireMsg.Content = JsonValue.Create(msg.Content);
        }

        // CJ-P0-2: serialize the OpenAI tool protocol fields. Assistant messages carry
        // their tool_calls (so the server can pair the following tool results); tool
        // result messages carry the tool_call_id they answer. Omitted when null.
        if (msg.ToolCalls is { Count: > 0 } toolCalls)
        {
            wireMsg.ToolCalls = toolCalls
                .Select(tc => new WireToolCall
                {
                    Id = tc.Id,
                    Type = "function",
                    Function = new WireFunctionCall { Name = tc.Name, Arguments = tc.JsonArguments }
                })
                .ToList();
        }

        if (!string.IsNullOrEmpty(msg.ToolCallId))
        {
            wireMsg.ToolCallId = msg.ToolCallId;
        }

        return wireMsg;
    }

    /// <summary>
    /// Probes the provider for its capabilities by querying GET {base}/v1/models.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The provider capabilities.</exception>
    public async Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var requestUrl = BuildUrl("/models");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
            AddAuth(request);
            using var response = await _httpClient.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                // If we can't fetch models, return capabilities from static table
                // Fall back to known capabilities for common servers
                return ProviderCapabilitiesFromConfigOrDefault();
            }

            var modelsJson = await response.Content.ReadAsStringAsync(ct);
            var models = JsonSerializer.Deserialize<ModelsResponse>(modelsJson, CaseInsensitiveOptions);

            // Static capability table based on known provider behaviors
            return ProbeCapabilitiesFromModels(models);
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested == false)
        {
            throw new ProviderUnreachableException(_baseUrl, $"Provider at {_baseUrl} did not respond during probe.", null);
        }
        catch (HttpRequestException)
        {
            throw new ProviderUnreachableException(_baseUrl, $"{_baseUrl} is unreachable during probe.", null);
        }
    }

    private static ProviderCapabilities ProbeCapabilitiesFromModels(ModelsResponse? models)
    {
        if (models?.Data == null || models.Data.Count == 0)
        {
            // No models info available; return default capabilities
            return new ProviderCapabilities(
                supportsTools: false,
                supportsVision: false,
                contextWindow: null);
        }

        var firstModel = models.Data[0];

        // Build a capability table based on model name/identifier
        bool supportsTools = SupportsToolsForModel(firstModel.Id);
        bool supportsVision = SupportsVisionForModel(firstModel.Id);
        int? contextWindow = ContextWindowForModel(firstModel.Id);

        return new ProviderCapabilities(supportsTools, supportsVision, contextWindow);
    }

    /// <summary>
    /// Default fallback capabilities when probing fails.
    /// </summary>
    private static ProviderCapabilities ProviderCapabilitiesFromConfigOrDefault()
    {
        // Default: assume basic capabilities; specific values will be filled in per-probe
        return new ProviderCapabilities(
            supportsTools: false,
            supportsVision: false,
            contextWindow: null);
    }

    /// <summary>
    /// CR-V2 F4: family/prefix match instead of exact-ID equality. Real provider
    /// deployments serve full model IDs ("Qwen4-35B-A3B-UD-Q4_K_XL", "llama-3.1-8b-128k"),
    /// which never matched the alias-only hash sets, so capable models were reported as
    /// tools=false / vision=false / contextWindow=null.
    /// </summary>
    private static bool MatchesModelFamily(string modelId, string[] families)
    {
        foreach (var family in families)
        {
            if (modelId.StartsWith(family, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SupportsToolsForModel(string modelId)
    {
        // Known model families that support tool calling (prefix match on the model ID;
        // "llama2"/"llama3"/"llama3.1" are subsumed by the "llama" family prefix).
        var toolSupportingFamilies = new[]
        {
            "qwen4", "qwen", "llama", "mixtral", "gemini", "gpt-4", "gpt-3.5",
            "default", "default-model"
        };

        return MatchesModelFamily(modelId, toolSupportingFamilies);
    }

    private static bool SupportsVisionForModel(string modelId)
    {
        // Qwen4 and other multimodal models support vision (prefix match; "mllama3" is
        // subsumed by the "mllama" family prefix).
        var visionSupportingFamilies = new[]
        {
            "qwen4", "qwen", "vision", "llava", "idefics",
            "mllama", "palm", "claude",
            "default", "default-model"
        };

        return MatchesModelFamily(modelId, visionSupportingFamilies);
    }

    private static int? ContextWindowForModel(string modelId)
    {
        // Known context windows per model family
        var contextWindows = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["qwen4"] = 131072,
            ["qwen"] = 32768,
            ["gpt-4o"] = 128000,
            ["gpt-4"] = 8192,
            ["gpt-3.5"] = 16384,
            ["default"] = 32768,
            ["default-model"] = 32768
        };

        if (contextWindows.TryGetValue(modelId, out var exact))
        {
            return exact;
        }

        // CR-V2 F4: longest known-family prefix match ("gpt-4o-mini" resolves to the
        // gpt-4o window, not gpt-4). Exact matching alone missed every real model ID.
        string? bestFamily = null;
        foreach (var family in contextWindows.Keys)
        {
            if (modelId.StartsWith(family, StringComparison.OrdinalIgnoreCase) &&
                (bestFamily is null || family.Length > bestFamily.Length))
            {
                bestFamily = family;
            }
        }

        if (bestFamily is not null)
        {
            return contextWindows[bestFamily];
        }

        // Fallback: extract a context hint from the model ID when it ends in "name-128k".
        // CR-V2 F4: anchored at the END of the ID — the old unanchored regex matched the
        // first digit run anywhere and reported "qwen4" itself as a 4-token window.
        var match = System.Text.RegularExpressions.Regex.Match(modelId, @"-(\d+)k$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var k) && k > 0 && k <= 100_000)
        {
            return k * 1000;
        }

        // CR-V2 F4: conservative default for unknown models — a real window beats null
        // (null made callers assume "no context info" and fall back to unsafe guesses).
        return contextWindows["default"];
    }

    private static string EnsureTrailingSlash(string url)
    {
        if (url.EndsWith('/'))
            return url;
        return url + '/';
    }

    /// <summary>
    /// Builds a full endpoint URL from the base URL and an API path (e.g. "/chat/completions").
    /// Handles base URLs that already include a trailing "/v1" or "/v1/" segment, so we never
    /// produce a doubled "/v1/v1/..." path.
    /// </summary>
    private string BuildUrl(string apiPath)
    {
        var baseUrl = EnsureTrailingSlash(_baseUrl);
        // Strip a trailing "/v1/" or "/v1" segment if present so we can re-add a single canonical prefix.
        if (baseUrl.EndsWith("v1/", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = baseUrl.Substring(0, baseUrl.Length - 3); // drop the "v1/"
        }
        else if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = EnsureTrailingSlash(baseUrl.Substring(0, baseUrl.Length - 3)); // drop "/v1", keep the slash
        }

        // Ensure exactly one leading slash on the path.
        if (!apiPath.StartsWith('/'))
        {
            apiPath = "/" + apiPath;
        }

        return baseUrl + "v1" + apiPath;
    }

    // CR-V2 F8: async end-to-end. The old sync `.Result` on ReadAsStreamAsync() blocked a
    // thread-pool thread and wrapped any stream failure in AggregateException, which escaped
    // the TaskCanceledException/HttpRequestException catch filters in CompleteAsync and
    // surfaced as a raw AggregateException instead of ProviderUnreachableException.
    private static async Task<PlannerResponse> ReadPlannerResponseAsync(HttpResponseMessage response, string providerUrl)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();

        ChatCompletionResponse? chatResponse;
        try
        {
            chatResponse = await JsonSerializer.DeserializeAsync<ChatCompletionResponse>(stream, CaseInsensitiveOptions);
        }
        catch (System.Text.Json.JsonException ex)
        {
            // Malformed/truncated/too-deep provider body: clean failure, never an unhandled crash.
            throw ProviderBadResponseException.Create(response.StatusCode, providerUrl,
                $"Provider returned an unparseable response body: {SecretScrubbber.Scrub(ex.Message)}");
        }

        var choice = chatResponse is { Choices.Count: > 0 } ? chatResponse.Choices[0] : null;

        var content = choice?.Message?.Content?.ToString() ?? string.Empty;
        var finishReason = string.IsNullOrEmpty(choice?.FinishReason) ? "stop" : choice!.FinishReason!;

        // CJ-P0-1: parse tool calls from choices[i].message.tool_calls (the OpenAI spec
        // location used by llama.cpp, vLLM, LM Studio and Ollama). Fall back to the
        // choice-level tool_calls only for non-conformant servers that emit it there.
        List<ToolCall>? parsedToolCalls = null;
        var wireToolCalls = (choice?.Message?.ToolCalls is { Count: > 0 } msgCalls)
            ? msgCalls
            : choice?.ToolCalls;
        if (wireToolCalls is { Count: > 0 } toolCalls)
        {
            parsedToolCalls = new List<ToolCall>();
            foreach (var tc in toolCalls)
            {
                if (tc?.Function is null) continue;
                var id = string.IsNullOrEmpty(tc.Id) ? Guid.NewGuid().ToString("N") : tc.Id;
                var args = string.IsNullOrEmpty(tc.Function.Arguments) ? "{}" : tc.Function.Arguments;
                parsedToolCalls.Add(new ToolCall(id, tc.Function.Name, args));
            }
            if (parsedToolCalls.Count == 0) parsedToolCalls = null;
        }

        var usage = chatResponse?.Usage;
        var parsedUsage = usage != null
            ? new Usage(usage.PromptTokens, usage.CompletionTokens)
            : new Usage(0, 0);

        return new PlannerResponse(content, parsedToolCalls, finishReason, parsedUsage);
    }

    /// <summary>
    /// Maps a MessageRole enum value to its OpenAI wire-format string.
    /// </summary>
    private static string RoleToString(MessageRole role) => role switch
    {
        MessageRole.System => "system",
        MessageRole.User => "user",
        MessageRole.Assistant => "assistant",
        MessageRole.Tool => "tool",
        _ => "user"
    };
}

/// <summary>
/// Root model for /v1/models response.
/// </summary>
internal class ModelsResponse
{
    /// <summary>The data array.</summary>
    public List<ModelInfo> Data { get; set; } = new();

    /// <summary>The object type.</summary>
    public string Object { get; set; } = "list";

    /// <summary>First page number.</summary>
    public int? Page { get; set; }

    /// <summary>Number of items per page.</summary>
    public int? PerPage { get; set; }
}

/// <summary>
/// Information about a model.
/// </summary>
internal class ModelInfo
{
    /// <summary>The model name/id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The object type.</summary>
    public string Object { get; set; } = "model";

    /// <summary>The model's ownership entity.</summary>
    public string OwnedBy { get; set; } = string.Empty;
}