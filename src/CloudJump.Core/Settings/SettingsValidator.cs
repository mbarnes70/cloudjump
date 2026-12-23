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

        // Connections.LlmEndpoint must be a valid absolute http/https URL.
        if (string.IsNullOrWhiteSpace(settings.Connections.LlmEndpoint))
        {
            errors.Add("Connections.LlmEndpoint is empty; it must be an absolute http(s) URL.");
        }
        else if (!Uri.TryCreate(settings.Connections.LlmEndpoint, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add(
                $"Connections.LlmEndpoint '{settings.Connections.LlmEndpoint}' is not an absolute http/https URL.");
        }

        // Connections.LlmModel must not be empty.
        if (string.IsNullOrWhiteSpace(settings.Connections.LlmModel))
        {
            errors.Add("Connections.LlmModel is empty; a model name is required.");
        }

        // Connections.TtsEndpoint, when set, must be a valid absolute http/https URL.
        if (!string.IsNullOrWhiteSpace(settings.Connections.TtsEndpoint))
        {
            if (!Uri.TryCreate(settings.Connections.TtsEndpoint, UriKind.Absolute, out var tts)
                || (tts.Scheme != Uri.UriSchemeHttp && tts.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add(
                    $"Connections.TtsEndpoint '{settings.Connections.TtsEndpoint}' is not an absolute http/https URL.");
            }
        }

        // Connections.ApiKeyEnvVar must be a non-empty, safe environment-variable name.
        if (string.IsNullOrWhiteSpace(settings.Connections.ApiKeyEnvVar))
        {
            errors.Add("Connections.ApiKeyEnvVar is empty; set the environment variable name that holds the API key.");
        }
        else
        {
            foreach (var ch in settings.Connections.ApiKeyEnvVar)
            {
                if (!char.IsLetterOrDigit(ch) && ch != '_')
                {
                    errors.Add(
                        $"Connections.ApiKeyEnvVar '{settings.Connections.ApiKeyEnvVar}' contains an invalid character '{ch}'." +
                        " Use letters, digits and underscores only.");
                    break;
                }
            }
        }

        // Connections.ReasoningEffort must be a known value.
        if (!ReasoningEfforts.Contains(settings.Connections.ReasoningEffort))
        {
            errors.Add(
                $"Connections.ReasoningEffort '{settings.Connections.ReasoningEffort}' is not valid." +
                " Allowed values: none, low, medium, high.");
        }

        // Connections.TimeoutSeconds must be positive.
        if (settings.Connections.TimeoutSeconds <= 0)
        {
            errors.Add(
                $"Connections.TimeoutSeconds is {settings.Connections.TimeoutSeconds}; it must be a positive number of seconds.");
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
