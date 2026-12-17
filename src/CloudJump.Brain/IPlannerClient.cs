namespace CloudJump.Brain;

/// <summary>
/// Interface for planner clients - the abstraction layer for model providers.
/// </summary>
public interface IPlannerClient
{
    /// <summary>
    /// Sends a chat completion request to the provider.
    /// </summary>
    /// <param name="req">The planner request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The planner response.</returns>
    /// <exception cref="ProviderUnreachableException">When the server is unreachable or times out.</exception>
    /// <exception cref="ProviderBadResponseException">When the server returns an error status.</exception>
    /// <exception cref="ModelNotAvailableException">When the requested model is not available.</exception>
    Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct);

    /// <summary>
    /// Probes the provider for its capabilities by querying its API.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The provider capabilities.</returns>
    Task<ProviderCapabilities> ProbeAsync(CancellationToken ct);
}