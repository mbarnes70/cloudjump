namespace CloudJump.Brain.Decider;

/// <summary>
/// Hop #1 of the decider chain: a small local model on the user's
/// inference box, called through the OpenAI-compatible client stack with
/// <c>response_format: json_schema</c>. Endpoint and model come from
/// <see cref="DeciderConfig"/> — never hardcoded.
/// </summary>
public sealed class LocalModelDecider : IDecider
{
    private readonly IPlannerClient _client;
    private readonly DeciderConfig _config;

    /// <summary>The decider name used as the <c>answered_by</c> marker.</summary>
    public string Name => "local-model";

    /// <summary>
    /// Creates a LocalModelDecider over an explicit planner client.
    /// </summary>
    /// <param name="client">The model client (OpenAI-compatible, fake in tests).</param>
    /// <param name="config">The decider configuration (endpoint/model/limits).</param>
    public LocalModelDecider(IPlannerClient client, DeciderConfig config)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// Answers a bounded question with the configured local model.
    /// The response is JSON-schema constrained and validated against the
    /// question's <c>SchemaName</c>; a malformed or mismatched response
    /// throws <see cref="System.Text.Json.JsonException"/> /
    /// <see cref="System.InvalidOperationException"/> so the chain can
    /// degrade to the next hop.
    /// </summary>
    public async Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
    {
        if (question is null)
            throw new ArgumentNullException(nameof(question));

        var req = DeciderSchemas.BuildRequest(
            question,
            model: _config.GetModel(),
            temperature: _config.Temperature,
            maxTokens: _config.MaxTokens);

        var resp = await _client.CompleteAsync(req, ct);
        var answer = DeciderAnswer.Parse(resp.Content, question.SchemaName);
        answer.AnsweredBy = Name;
        return answer;
    }

    /// <summary>
    /// Builds a LocalModelDecider whose client is an
    /// <see cref="OpenAiCompatibleClient"/> created from the config's
    /// provider string, endpoint, and key env var.
    /// </summary>
    public static LocalModelDecider CreateFromConfig(DeciderConfig config)
    {
        var provider = ProviderString.Parse(config.Provider);
        if (!provider.IsOpenAICompatible)
        {
            throw new ArgumentException(
                $"CreateFromConfig supports openai-compatible providers only; got '{provider.Vendor}'.",
                nameof(config));
        }

        var endpoint = config.Endpoint ?? provider.Model;
        var client = new OpenAiCompatibleClient(new OpenAiCompatibleClientOptions
        {
            BaseUrl = endpoint,
            ApiKeyEnvironmentVariable = config.ApiKeyEnvironmentVariable,
            DefaultTimeoutSeconds = config.DefaultTimeoutSeconds
        });
        return new LocalModelDecider(new PlannerClientAdapter(client), config);
    }
}
