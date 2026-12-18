namespace CloudJump.Brain.Decider;

/// <summary>
/// Hop #2 of the decider chain: ask the planner provider itself with
/// <c>response_format: json_schema</c> — the planner's 35B model is
/// overkill for bounded questions, but it beats falling through to
/// heuristics when the local box is down.
/// </summary>
public sealed class PlannerStructuredDecider : IDecider
{
    private readonly IPlannerClient _client;
    private readonly Planner.PlannerConfig _config;

    /// <summary>The decider name used as the <c>answered_by</c> marker.</summary>
    public string Name => "planner-structured";

    /// <summary>
    /// Creates a PlannerStructuredDecider over an explicit planner client.
    /// </summary>
    /// <param name="client">The planner client (usually the same one the planner loop uses).</param>
    /// <param name="config">The planner configuration (provider/model).</param>
    public PlannerStructuredDecider(IPlannerClient client, Planner.PlannerConfig config)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// Answers a bounded question using the planner provider's structured
    /// output. Malformed or mismatched responses throw so the chain can
    /// degrade to the next hop.
    /// </summary>
    public async Task<DeciderAnswer> AskAsync(DeciderQuestion question, CancellationToken ct = default)
    {
        if (question is null)
            throw new ArgumentNullException(nameof(question));

        var model = _config.ModelOverride ?? ProviderString.Parse(_config.Provider).Model;
        var req = DeciderSchemas.BuildRequest(question, model);
        var resp = await _client.CompleteAsync(req, ct);
        var answer = DeciderAnswer.Parse(resp.Content, question.SchemaName);
        answer.AnsweredBy = Name;
        return answer;
    }
}
