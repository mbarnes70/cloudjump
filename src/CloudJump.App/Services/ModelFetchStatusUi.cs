namespace CloudJump.App.Services;

/// <summary>
/// FB-11 UI wiring: pure status-to-UI-label mapper for model-fetch outcomes.
/// Keeps the never-silent contract testable — every non-success
/// <see cref="ModelsFetchStatus"/> produces a user-visible reason string; the
/// MainWindow status dot shows green/red from <see cref="IsSuccess"/> and the
/// reason via the tooltip.
/// </summary>
public static class ModelFetchStatusUi
{
    /// <summary>True only for <see cref="ModelsFetchStatus.Success"/>.</summary>
    public static bool IsSuccess(ModelsFetchStatus status) => status == ModelsFetchStatus.Success;

    /// <summary>
    /// Human-readable status label for the model-fetch UI affordance.
    /// Success yields a confirmation; every failure yields "why the list is
    /// empty", preferring the typed result's own message and falling back to a
    /// per-state default so the label is NEVER empty on a failure.
    /// </summary>
    public static string Describe(ModelsFetchStatus status, string? errorMessage)
    {
        // Special-case 401 Unauthorized: provide actionable guidance instead of bare status code
        if (status == ModelsFetchStatus.HttpError && 
            !string.IsNullOrWhiteSpace(errorMessage) && 
            errorMessage.Contains("401", StringComparison.OrdinalIgnoreCase))
        {
            return "Endpoint rejected the API key — check the qwen4 preset key / Settings > API Key";
        }

        return status switch
        {
            ModelsFetchStatus.Success => "Models loaded",
            ModelsFetchStatus.NotConfigured => NonEmpty(errorMessage, "Endpoint not configured — enter a service URL in Settings first."),
            ModelsFetchStatus.Timeout => NonEmpty(errorMessage, "Request to the endpoint timed out."),
            ModelsFetchStatus.HttpError => NonEmpty(errorMessage, "Endpoint returned an HTTP error."),
            ModelsFetchStatus.NetworkError => NonEmpty(errorMessage, "Host unreachable or network error."),
            ModelsFetchStatus.UnexpectedError => NonEmpty(errorMessage, "Unexpected error fetching models."),
            _ => NonEmpty(errorMessage, "Unknown model-fetch state."),
        };
    }

    private static string NonEmpty(string? message, string fallback)
        => string.IsNullOrWhiteSpace(message) ? fallback : message.Trim();
}
