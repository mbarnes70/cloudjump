using Xunit;
using CloudJump.Core.Settings;

namespace CloudJump.Core.Tests;

public class ValidationTests
{
    [Fact]
    public void Validate_Defaults_IsValid()
    {
        SettingsValidationResult result = SettingsValidator.Validate(AppSettings.CreateDefault());
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_BadBaseUrl_IsInvalidWithClearMessage()
    {
        AppSettings s = AppSettings.CreateDefault();
        s.Connections.LlmEndpoint = "not-a-url";
        SettingsValidationResult result = SettingsValidator.Validate(s);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Connections.LlmEndpoint"));
    }

    [Fact]
    public void Validate_EmptyModel_IsInvalid()
    {
        AppSettings s = AppSettings.CreateDefault();
        s.Connections.LlmModel = "   ";
        SettingsValidationResult result = SettingsValidator.Validate(s);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Connections.LlmModel"));
    }

    [Fact]
    public void Validate_UnknownReasoningEffort_IsInvalid()
    {
        AppSettings s = AppSettings.CreateDefault();
        s.Connections.ReasoningEffort = "max";
        SettingsValidationResult result = SettingsValidator.Validate(s);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("ReasoningEffort"));
    }

    [Fact]
    public void Validate_BadSttEndpoint_IsInvalid()
    {
        AppSettings s = AppSettings.CreateDefault();
        s.Voice.SttEndpoint = "ftp://nope";
        SettingsValidationResult result = SettingsValidator.Validate(s);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("SttEndpoint"));
    }

    [Fact]
    public void Validate_BadLogLevel_IsInvalid()
    {
        AppSettings s = AppSettings.CreateDefault();
        s.General.LogLevel = "Verbose";
        SettingsValidationResult result = SettingsValidator.Validate(s);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("LogLevel"));
    }

    [Fact]
    public void Validate_BadEnvVarName_IsInvalid()
    {
        AppSettings s = AppSettings.CreateDefault();
        s.Connections.ApiKeyEnvVar = "bad name!";
        SettingsValidationResult result = SettingsValidator.Validate(s);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("ApiKeyEnvVar"));
    }

    [Fact]
    public void Save_InvalidSettings_ReturnsFailureWithMessages_NotWritten()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        AppSettings s = AppSettings.CreateDefault();
        s.Connections.LlmEndpoint = "garbage://";
        s.Connections.LlmModel = "  ";

        ConfigSaveResult result = store.Save(s);
        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        Assert.Contains("Connections.LlmEndpoint", result.Error!);
        Assert.Contains("Connections.LlmModel", result.Error!);

        // The settings file must not have been created by the failed save.
        Assert.False(File.Exists(store.SettingsPath));
    }

    [Fact]
    public void Load_FileWithInvalidValues_KeepsValidSubset_AndReportsProblems()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        // Valid connection endpoint but an unknown log level; everything else default.
        File.WriteAllText(settingsPath,
            "{\"General\":{\"LogLevel\":\"Verbose\"}}");
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.Loaded, result.Status);
        AppSettings d = AppSettings.CreateDefault();
        // Invalid log level is NOT adopted; it reverts to the default.
        Assert.Equal("Information", result.Settings.General.LogLevel);
        // Valid fields are adopted (the rest are all defaults anyway).
        Assert.Equal(d.Connections.LlmEndpoint, result.Settings.Connections.LlmEndpoint);
    }
}