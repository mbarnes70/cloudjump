using Xunit;
using CloudJump.Core.Settings;

namespace CloudJump.Core.Tests;

public class DefaultsTests
{
    [Fact]
    public void CreateDefault_SetsEveryDocumentedDefault()
    {
        AppSettings s = AppSettings.CreateDefault();

        Assert.Equal("http://192.168.5.70:8096/v1", s.Connections.LlmEndpoint);
        Assert.Equal("qwen4-35b", s.Connections.LlmModel);
        Assert.Equal("CLOUDJUMP_API_KEY", s.Connections.ApiKeyEnvVar);
        Assert.Equal("none", s.Connections.ReasoningEffort);
        Assert.True(s.Connections.TimeoutSeconds > 0);

        Assert.Equal(SessionMode.DryRun, s.Mode.DefaultMode);

        Assert.Equal(WhisperModel.Small, s.Voice.Model);
        Assert.False(string.IsNullOrWhiteSpace(s.Voice.PttHotkey));
        Assert.Equal("", s.Voice.SttLanguage);
        Assert.Equal("http://127.0.0.1:8080/v1", s.Voice.SttEndpoint);

        Assert.False(s.General.StartWithWindows);
        Assert.Equal("Information", s.General.LogLevel);
    }

    [Fact]
    public void Load_NoFile_ReturnsDefaultsAndStatusDefaults()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.Defaults, result.Status);
        AppSettings expected = AppSettings.CreateDefault();
        Assert.Equal(expected.Connections.LlmEndpoint, result.Settings.Connections.LlmEndpoint);
        Assert.Equal(expected.Mode.DefaultMode, result.Settings.Mode.DefaultMode);
        Assert.Equal(expected.Voice.Model, result.Settings.Voice.Model);
        Assert.Equal(expected.General.LogLevel, result.Settings.General.LogLevel);
    }

    [Fact]
    public void Load_EmptyJsonObject_AppliesDefaultsForMissingFields()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(settingsPath, "{}");
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.Loaded, result.Status);
        AppSettings d = AppSettings.CreateDefault();
        Assert.Equal(d.Connections.LlmEndpoint, result.Settings.Connections.LlmEndpoint);
        Assert.Equal(d.Mode.DefaultMode, result.Settings.Mode.DefaultMode);
        Assert.Equal(d.Voice.Model, result.Settings.Voice.Model);
        Assert.Equal(d.Voice.SttEndpoint, result.Settings.Voice.SttEndpoint);
    }

    [Fact]
    public void Load_PartialObject_FillsMissingFieldsFromDefaults()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        // Only a couple of fields set; everything else must come from defaults.
        File.WriteAllText(settingsPath,
            "{\"Mode\":{\"DefaultMode\":\"Drive\"},\"General\":{\"StartWithWindows\":true}}");
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.Loaded, result.Status);
        Assert.Equal(SessionMode.Drive, result.Settings.Mode.DefaultMode);
        Assert.True(result.Settings.General.StartWithWindows);
        AppSettings d = AppSettings.CreateDefault();
        Assert.Equal(d.Connections.LlmEndpoint, result.Settings.Connections.LlmEndpoint);
        Assert.Equal(d.Voice.Model, result.Settings.Voice.Model);
    }
}