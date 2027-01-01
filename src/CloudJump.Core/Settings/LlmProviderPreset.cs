using System.Collections.Generic;

namespace CloudJump.Core.Settings;

/// <summary>
/// Represents a pre-configured LLM provider preset for the endpoint dropdown.
/// </summary>
public sealed record LlmProviderPreset
{
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    public bool IsCustom { get; init; } = false;

    /// <summary>
    /// Default model name for this preset (e.g., "qwen4-35b"). Empty if not specified.
    /// </summary>
    public string Model { get; init; } = "";

    /// <summary>
    /// Default API key for this preset (user-approved LAN-only key for the qwen4 dev preset).
    /// Empty if not specified.
    /// </summary>
    public string ApiKey { get; init; } = "";

    /// <summary>
    /// The built-in provider presets for the LLM endpoint dropdown.
    ///
    /// FUTURE-REMOVAL NOTE (user, 2026-12-25): The local qwen4 dev endpoint
    /// (192.168.5.70:8096) is included for convenience during active development.
    /// A decision needs to be made about when to remove it from the dropdown.
    /// </summary>
    public static IReadOnlyList<LlmProviderPreset> BuiltInPresets { get; } = new List<LlmProviderPreset>
    {
        new LlmProviderPreset
        {
            Name = "OpenAI",
            Url = "https://api.openai.com/v1",
            IsCustom = false
        },
        new LlmProviderPreset
        {
            Name = "Anthropic",
            Url = "https://api.anthropic.com/v1/",
            IsCustom = false
        },
        new LlmProviderPreset
        {
            Name = "Google Gemini",
            Url = "https://generativelanguage.googleapis.com/v1beta/openai/",
            IsCustom = false
        },
        // FUTURE-REMOVAL NOTE: This dev endpoint should be removed when the
        // local qwen4 server is no longer used during active development.
        // API key is the user-approved LAN-only key (HERMES_PROVIDER_QWEN4_35B_F80F1A33_API_KEY),
        // rotated at project end. Do not hard-code elsewhere.
        new LlmProviderPreset
        {
            Name = "Local qwen4 (dev)",
            Url = "http://192.168.5.70:8096/v1",
            Model = "qwen4-35b",
            ApiKey = "3268d9660a601d2bf612d0120b0284db",
            IsCustom = false
        },
        new LlmProviderPreset
        {
            Name = "Custom...",
            Url = "",
            IsCustom = true
        }
    };

    /// <summary>
    /// Finds the matching preset for a given URL, or returns null if no preset matches.
    /// </summary>
    public static LlmProviderPreset? FindByUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        foreach (var preset in BuiltInPresets)
        {
            if (!preset.IsCustom && string.Equals(preset.Url, url, System.StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }
        return null;
    }

    /// <summary>
    /// Gets the display name for a URL. If it matches a preset, returns the preset name;
    /// otherwise returns "Custom..." to indicate a custom endpoint.
    /// </summary>
    public static string GetDisplayNameForUrl(string url)
    {
        var preset = FindByUrl(url);
        if (preset is not null)
            return preset.Name;
        return "Custom...";
    }
}
