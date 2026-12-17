namespace CloudJump.Brain;

/// <summary>
/// Capability report from probing a provider.
/// </summary>
public class ProviderCapabilities
{
    /// <summary>Whether the provider supports tool calls.</summary>
    public bool SupportsTools { get; }

    /// <summary>Whether the provider supports vision/multimodal input.</summary>
    public bool SupportsVision { get; }

    /// <summary>The context window size in tokens, when known.</summary>
    public int? ContextWindow { get; }

    /// <summary>Creates a ProviderCapabilities instance.</summary>
    /// <param name="supportsTools">Whether tool calls are supported.</param>
    /// <param name="supportsVision">Whether vision/multimodal is supported.</param>
    /// <param name="contextWindow">The context window size in tokens, or null if unknown.</param>
    public ProviderCapabilities(bool supportsTools, bool supportsVision, int? contextWindow)
    {
        SupportsTools = supportsTools;
        SupportsVision = supportsVision;
        ContextWindow = contextWindow;
    }
}