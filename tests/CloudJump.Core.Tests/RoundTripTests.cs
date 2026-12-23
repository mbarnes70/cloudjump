using Xunit;
using CloudJump.Core.Settings;

namespace CloudJump.Core.Tests;

public class RoundTripTests
{
    [Fact]
    public void Save_Then_Load_RoundTripsAllValues()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        AppSettings original = AppSettings.CreateDefault();
        original.Provider.BaseUrl = "http://10.0.0.5:11434/v1";
        original.Provider.Model = "qwen3-8b";
        original.Provider.ApiKeyEnvVar = "MY_LLM_KEY";
        original.Provider.ReasoningEffort = "low";
        original.Provider.TimeoutSeconds = 120;
        original.Mode.DefaultMode = SessionMode.Background;
        original.Voice.Model = WhisperModel.Turbo;
        original.Voice.PttHotkey = "Ctrl+Alt+M";
        original.Voice.SttLanguage = "de";
        original.Voice.SttEndpoint = "http://localhost:9000/v1";
        original.Voice.ServerExecutablePath = @"C:\tools\whisper-server.exe";
        original.Voice.WakeWord = "hey cloud";
        original.General.StartWithWindows = true;
        original.General.LogLevel = "Debug";
        original.General.CoordinateInputEnabled = true;

        ConfigSaveResult saved = store.Save(original);
        Assert.True(saved.Success, saved.Error ?? "expected save to succeed");

        ConfigLoadResult loaded = store.Load();
        Assert.Equal(ConfigLoadStatus.Loaded, loaded.Status);

        AppSettings r = loaded.Settings;
        Assert.Equal("http://10.0.0.5:11434/v1", r.Provider.BaseUrl);
        Assert.Equal("qwen3-8b", r.Provider.Model);
        Assert.Equal("MY_LLM_KEY", r.Provider.ApiKeyEnvVar);
        Assert.Equal("low", r.Provider.ReasoningEffort);
        Assert.Equal(120, r.Provider.TimeoutSeconds);
        Assert.Equal(SessionMode.Background, r.Mode.DefaultMode);
        Assert.Equal(WhisperModel.Turbo, r.Voice.Model);
        Assert.Equal("Ctrl+Alt+M", r.Voice.PttHotkey);
        Assert.Equal("de", r.Voice.SttLanguage);
        Assert.Equal("http://localhost:9000/v1", r.Voice.SttEndpoint);
        Assert.Equal(@"C:\tools\whisper-server.exe", r.Voice.ServerExecutablePath);
        Assert.Equal("hey cloud", r.Voice.WakeWord);
        Assert.True(r.General.StartWithWindows);
        Assert.Equal("Debug", r.General.LogLevel);
        Assert.True(r.General.CoordinateInputEnabled);
    }

    [Fact]
    public void Save_Defaults_Then_Load_ReturnsEquivalentDefaults()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);
        AppSettings d = AppSettings.CreateDefault();

        Assert.True(store.Save(d).Success);

        ConfigLoadResult result = store.Load();
        Assert.Equal(ConfigLoadStatus.Loaded, result.Status);
        Assert.Equal(d.Provider.BaseUrl, result.Settings.Provider.BaseUrl);
        Assert.Equal(d.Mode.DefaultMode, result.Settings.Mode.DefaultMode);
        Assert.Equal(d.Voice.SttEndpoint, result.Settings.Voice.SttEndpoint);
    }

    [Fact]
    public void Save_OverwritesExistingFile()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        AppSettings first = AppSettings.CreateDefault();
        first.Provider.Model = "model-a";
        Assert.True(store.Save(first).Success);

        AppSettings second = AppSettings.CreateDefault();
        second.Provider.Model = "model-b";
        Assert.True(store.Save(second).Success);

        ConfigLoadResult result = store.Load();
        Assert.Equal("model-b", result.Settings.Provider.Model);
    }

    [Fact]
    public void Save_Then_Load_VoiceExecutablePathAndWakeWord_RoundTripEmptyDefaults()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        AppSettings defaults = AppSettings.CreateDefault();
        Assert.Equal("", defaults.Voice.ServerExecutablePath);
        Assert.Equal("", defaults.Voice.WakeWord);

        Assert.True(store.Save(defaults).Success);
        ConfigLoadResult loaded = store.Load();
        Assert.Equal(ConfigLoadStatus.Loaded, loaded.Status);
        Assert.Equal("", loaded.Settings.Voice.ServerExecutablePath);
        Assert.Equal("", loaded.Settings.Voice.WakeWord);
    }

    [Fact]
    public void VoiceClone_CopiesExecutablePathAndWakeWord()
    {
        VoiceSettings v = AppSettings.CreateDefault().Voice;
        v.ServerExecutablePath = @"C:\tools\whisper-server.exe";
        v.WakeWord = "hey cloud";

        VoiceSettings clone = v.Clone();

        Assert.Equal(v.ServerExecutablePath, clone.ServerExecutablePath);
        Assert.Equal(v.WakeWord, clone.WakeWord);

        // Mutating the clone must not affect the original.
        clone.ServerExecutablePath = "changed";
        clone.WakeWord = "changed";
        Assert.Equal(@"C:\tools\whisper-server.exe", v.ServerExecutablePath);
        Assert.Equal("hey cloud", v.WakeWord);
    }
}
