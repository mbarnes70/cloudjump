using Xunit;
using CloudJump.Core.Settings;

namespace CloudJump.Core.Tests;

/// <summary>
/// Tests for the LLM provider preset dropdown (FB-18-F5).
/// Covers: preset->URL mapping, custom passthrough, settings round-trip,
/// and preset selection persistence.
/// </summary>
public class LlmProviderPresetTests
{
    [Fact]
    public void BuiltInPresets_ContainsAllExpectedProviders()
    {
        var presets = LlmProviderPreset.BuiltInPresets;

        Assert.Equal(5, presets.Count);

        var names = presets.Select(p => p.Name).ToList();
        Assert.Contains("OpenAI", names);
        Assert.Contains("Anthropic", names);
        Assert.Contains("Google Gemini", names);
        Assert.Contains("Local qwen4 (dev)", names);
        Assert.Contains("Custom...", names);
    }

    [Fact]
    public void FindByUrl_MatchesOpenAiUrl()
    {
        var preset = LlmProviderPreset.FindByUrl("https://api.openai.com/v1");
        Assert.NotNull(preset);
        Assert.Equal("OpenAI", preset!.Name);
        Assert.Equal("https://api.openai.com/v1", preset.Url);
    }

    [Fact]
    public void FindByUrl_MatchesAnthropicUrl()
    {
        var preset = LlmProviderPreset.FindByUrl("https://api.anthropic.com/v1/");
        Assert.NotNull(preset);
        Assert.Equal("Anthropic", preset!.Name);
        Assert.Equal("https://api.anthropic.com/v1/", preset.Url);
    }

    [Fact]
    public void FindByUrl_MatchesGoogleGeminiUrl()
    {
        var preset = LlmProviderPreset.FindByUrl("https://generativelanguage.googleapis.com/v1beta/openai/");
        Assert.NotNull(preset);
        Assert.Equal("Google Gemini", preset!.Name);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/", preset.Url);
    }

    [Fact]
    public void FindByUrl_MatchesLocalQwen4DevUrl()
    {
        var preset = LlmProviderPreset.FindByUrl("http://192.168.5.70:8096/v1");
        Assert.NotNull(preset);
        Assert.Equal("Local qwen4 (dev)", preset!.Name);
        Assert.Equal("http://192.168.5.70:8096/v1", preset.Url);
    }

    [Fact]
    public void FindByUrl_CaseInsensitive()
    {
        var preset = LlmProviderPreset.FindByUrl("HTTPS://API.OPENAI.COM/V1");
        Assert.NotNull(preset);
        Assert.Equal("OpenAI", preset!.Name);
    }

    [Fact]
    public void FindByUrl_CustomUrl_ReturnsNull()
    {
        var preset = LlmProviderPreset.FindByUrl("http://my-custom-endpoint.local:1234/v1");
        Assert.Null(preset);
    }

    [Fact]
    public void FindByUrl_EmptyUrl_ReturnsNull()
    {
        Assert.Null(LlmProviderPreset.FindByUrl(""));
        Assert.Null(LlmProviderPreset.FindByUrl(null!));
        Assert.Null(LlmProviderPreset.FindByUrl("   "));
    }

    [Fact]
    public void FindByUrl_CustomPresetTag_ReturnsNull()
    {
        // The "Custom..." preset has an empty URL; FindByUrl should not match it.
        var preset = LlmProviderPreset.FindByUrl("");
        Assert.Null(preset);
    }

    [Fact]
    public void GetDisplayNameForUrl_KnownPreset_ReturnsPresetName()
    {
        Assert.Equal("OpenAI", LlmProviderPreset.GetDisplayNameForUrl("https://api.openai.com/v1"));
        Assert.Equal("Anthropic", LlmProviderPreset.GetDisplayNameForUrl("https://api.anthropic.com/v1/"));
    }

    [Fact]
    public void GetDisplayNameForUrl_CustomUrl_ReturnsCustomLabel()
    {
        Assert.Equal("Custom...", LlmProviderPreset.GetDisplayNameForUrl("http://unknown.endpoint.local/v1"));
    }

    [Fact]
    public void SettingsRoundTrip_PresetSelection_PersistsCorrectly()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        // Save with a known preset URL
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "https://api.openai.com/v1";
        store.Save(settings);

        // Load and verify the preset matches
        var loaded = store.Load();
        var preset = LlmProviderPreset.FindByUrl(loaded.Settings.Connections.LlmEndpoint);
        Assert.NotNull(preset);
        Assert.Equal("OpenAI", preset!.Name);
    }

    [Fact]
    public void SettingsRoundTrip_CustomUrl_PersistsCorrectly()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        // Save with a custom URL
        var settings = AppSettings.CreateDefault()!;
        settings.Connections.LlmEndpoint = "http://my-custom-endpoint.local:1234/v1";
        store.Save(settings);

        // Load and verify no preset matches (custom)
        var loaded = store.Load();
        var preset = LlmProviderPreset.FindByUrl(loaded.Settings.Connections.LlmEndpoint);
        Assert.Null(preset);
        Assert.Equal("http://my-custom-endpoint.local:1234/v1", loaded.Settings.Connections.LlmEndpoint);
    }

    [Fact]
    public void SettingsRoundTrip_DefaultEndpoint_IsLocalQwen4()
    {
        // The default endpoint is the local qwen4 dev URL
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        var loaded = store.Load();
        Assert.Equal("http://192.168.5.70:8096/v1", loaded.Settings.Connections.LlmEndpoint);

        // It should match the "Local qwen4 (dev)" preset
        var preset = LlmProviderPreset.FindByUrl(loaded.Settings.Connections.LlmEndpoint);
        Assert.NotNull(preset);
        Assert.Equal("Local qwen4 (dev)", preset!.Name);
    }

    [Fact]
    public void Qwen4DevPreset_HasModelAndApiKey()
    {
        var preset = LlmProviderPreset.FindByUrl("http://192.168.5.70:8096/v1");
        Assert.NotNull(preset);
        Assert.Equal("qwen4-35b", preset!.Model);
        Assert.False(string.IsNullOrWhiteSpace(preset.ApiKey), "qwen4 dev preset should have a default API key");
    }

    [Fact]
    public void BuiltInPresets_OnlyQwen4DevHasModelAndApiKey()
    {
        // Only the qwen4 dev preset should have Model/ApiKey populated; others are empty
        foreach (var preset in LlmProviderPreset.BuiltInPresets)
        {
            if (preset.Name == "Local qwen4 (dev)")
            {
                Assert.False(string.IsNullOrWhiteSpace(preset.Model));
                Assert.False(string.IsNullOrWhiteSpace(preset.ApiKey));
            }
            else if (!preset.IsCustom) // Skip "Custom..." which has empty URL
            {
                Assert.True(string.IsNullOrWhiteSpace(preset.Model), $"Preset {preset.Name} should not have a default model");
                Assert.True(string.IsNullOrWhiteSpace(preset.ApiKey), $"Preset {preset.Name} should not have a default API key");
            }
        }
    }
}
