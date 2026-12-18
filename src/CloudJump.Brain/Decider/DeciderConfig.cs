namespace CloudJump.Brain.Decider;

/// <summary>
/// Configuration for model-backed deciders, in the style of
/// <see cref="Planner.PlannerConfig"/>. Endpoint and model are config,
/// never hardcoded — a small local model on a LAN inference box
/// (e.g. 192.168.5.15:8081) is a first-class citizen.
/// </summary>
public sealed class DeciderConfig
{
    /// <summary>
    /// The provider string, <c>vendor:model</c> (e.g.
    /// <c>openai-compatible:qwen2.5-coder-3b@http://192.168.5.15:8081</c>
    /// or <c>fake:test-model</c> in tests).
    /// </summary>
    public required string Provider { get; init; }

    /// <summary>Optional model override for the provider.</summary>
    public string? ModelOverride { get; init; }

    /// <summary>
    /// The base URL for <c>openai-compatible</c> providers, when not encoded
    /// in the provider string (e.g. <c>http://192.168.5.15:8081</c>).
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>The API-key environment variable, or null for LAN servers.</summary>
    public string? ApiKeyEnvironmentVariable { get; init; }

    /// <summary>Default HTTP timeout in seconds for decider requests.</summary>
    public int DefaultTimeoutSeconds { get; init; } = 30;

    /// <summary>The per-hop decider timeout in milliseconds.</summary>
    public int HopTimeoutMilliseconds { get; init; } = 5000;

    /// <summary>Sampling temperature; deciders use 0 for deterministic answers.</summary>
    public double Temperature { get; init; } = 0.0;

    /// <summary>Maximum completion tokens; decider answers are tiny.</summary>
    public int MaxTokens { get; init; } = 512;

    /// <summary>
    /// The effective model name: the model override when set, otherwise the
    /// model part of the provider string.
    /// </summary>
    public string GetModel()
    {
        if (!string.IsNullOrEmpty(ModelOverride))
            return ModelOverride;
        return ProviderString.Parse(Provider).Model;
    }
}
