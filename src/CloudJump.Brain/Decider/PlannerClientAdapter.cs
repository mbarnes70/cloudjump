namespace CloudJump.Brain.Decider;

/// <summary>
/// Adapts <see cref="OpenAiCompatibleClient"/> to <see cref="IPlannerClient"/>
/// without modifying the existing client class (scope rule: existing Brain
/// files are not modified by this task; all new code lives in Decider/).
/// </summary>
public sealed class PlannerClientAdapter : IPlannerClient
{
    private readonly OpenAiCompatibleClient _client;

    /// <summary>
    /// Creates an adapter over an existing OpenAI-compatible client.
    /// </summary>
    /// <param name="client">The client to adapt.</param>
    public PlannerClientAdapter(OpenAiCompatibleClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>
    /// Forwards a completion request to the wrapped client.
    /// </summary>
    public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct) =>
        _client.CompleteAsync(req, ct);

    /// <summary>
    /// Forwards a capability probe to the wrapped client.
    /// </summary>
    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct) =>
        _client.ProbeAsync(ct);
}
