using CloudJump.Brain;

namespace CloudJump.App;

/// <summary>
/// Adapter that exposes <see cref="OpenAiCompatibleClient"/> as <see cref="IPlannerClient"/>,
/// since the Brain project's concrete client does not implement the interface directly.
/// </summary>
public sealed class OpenAiPlannerClientAdapter : IPlannerClient
{
    private readonly OpenAiCompatibleClient _client;

    public OpenAiPlannerClientAdapter(OpenAiCompatibleClient client)
    {
        _client = client;
    }

    public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
        => _client.CompleteAsync(req, ct);

    public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct)
        => _client.ProbeAsync(ct);
}
