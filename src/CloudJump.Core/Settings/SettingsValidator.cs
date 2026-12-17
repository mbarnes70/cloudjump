using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudJump.Core.Settings;

/// <summary>
/// Validation result for a settings object.
/// </summary>
public sealed class SettingsValidationResult
{
    public bool IsValid { get; }
    public IReadOnlyList<string> Errors { get; }

    public SettingsValidationResult()
    {
        Errors = Array.Empty<string>();
        IsValid = true;
    }

    public SettingsValidationResult(IEnumerable<string> errors)
    {
        Errors = errors.ToList();
        IsValid = Errors.Count == 0;
    }
}

/// <summary>
/// Validates an <see cref="AppSettings"/> instance, reporting clear, actionable
/// messages for each problem found.
/// </summary>
public static class SettingsValidator
{
    private static readonly HashSet<string> ReasoningEfforts =
        new(StringComparer.OrdinalIgnoreCase) { "none", "low", "medium", "high" };

    private static readonly HashSet<string> LogLevels =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Trace", "Debug", "Information", "Warning", "Error", "Critical", "None"
        };

    /// <summary>
    /// Validates a settings object. Returns a result with a clear list of error
    /// messages; never throws for malformed data.
    /// </summary>
    public static SettingsValidationResult Validate(AppSettings settings)
    {
        var errors = new List<string>();

        // Provider.BaseUrl must be a valid absolute http/https URL.
        if (string.IsNullOrWhiteSpace(settings.Provider.BaseUrl))
        {
            errors.Add("Provider.BaseUrl is empty; it must be an absolute http(s) URL.");
        }
        else if (!Uri.TryCreate(settings.Provider.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add(
                $"Provider.BaseUrl '{settings.Provider.BaseUrl}' is not an absolute http/https URL.");
        }

        // Provider.Model must not be empty.
        if (string.IsNullOrWhiteSpace(settings.Provider.Model))
        {
            errors.Add("Provider.Model is empty; a model name is required.");
        }

        // Provider.ApiKeyEnvVar must be a non-empty, safe environment-variable name.
        if (string.IsNullOrWhiteSpace(settings.Provider.ApiKeyEnvVar))
        {
            errors.Add("Provider.ApiKeyEnvVar is empty; set the environment variable name that holds the API key.");
        }
        else
        {
            foreach (var ch in settings.Provider.ApiKeyEnvVar)
            {
                if (!char.IsLetterOrDigit(ch) && ch != '_')
                {
                    errors.Add(
                        $"Provider.ApiKeyEnvVar '{settings.Provider.ApiKeyEnvVar}' contains an invalid character '{ch}'." +
                        " Use letters, digits and underscores only.");
                    break;
                }
            }
        }

        // Provider.ReasoningEffort must be a known value.
        if (!ReasoningEfforts.Contains(settings.Provider.ReasoningEffort))
        {
            errors.Add(
                $"Provider.ReasoningEffort '{settings.Provider.ReasoningEffort}' is not valid." +
                " Allowed values: none, low, medium, high.");
        }

        // Provider.TimeoutSeconds must be positive.
        if (settings.Provider.TimeoutSeconds <= 0)
        {
            errors.Add(
                $"Provider.TimeoutSeconds is {settings.Provider.TimeoutSeconds}; it must be a positive number of seconds.");
        }

        // Voice.SttEndpoint must be a valid absolute URL.
        if (string.IsNullOrWhiteSpace(settings.Voice.SttEndpoint))
        {
            errors.Add("Voice.SttEndpoint is empty; it must be an absolute http(s) URL.");
        }
        else if (!Uri.TryCreate(settings.Voice.SttEndpoint, UriKind.Absolute, out var stt)
                 || (stt.Scheme != Uri.UriSchemeHttp && stt.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add(
                $"Voice.SttEndpoint '{settings.Voice.SttEndpoint}' is not an absolute http/https URL.");
        }

        // General.LogLevel must be a known value.
        if (!LogLevels.Contains(settings.General.LogLevel))
        {
            errors.Add(
                $"General.LogLevel '{settings.General.LogLevel}' is not valid." +
                " Allowed values: Trace, Debug, Information, Warning, Error, Critical, None.");
        }

        return new SettingsValidationResult(errors);
    }
}
