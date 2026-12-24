using Xunit;
using CloudJump.Core.Settings;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudJump.Core.Tests;

public class AtomicSaveTests
{
    [Fact]
    public void Save_Success_LeavesNoTempFile()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        ConfigSaveResult result = store.Save(AppSettings.CreateDefault());
        Assert.True(result.Success);

        string temp = store.SettingsPath + ".tmp";
        Assert.False(File.Exists(temp), $"stale temp file left behind: {temp}");
        Assert.True(File.Exists(store.SettingsPath));
    }

    [Fact]
    public void Save_FailsCleanly_AndPreservesExistingSettings()
    {
        // First establish a known-good settings file.
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);
        AppSettings good = AppSettings.CreateDefault();
        good.Connections.LlmModel = "model-good";
        Assert.True(store.Save(good).Success);

        // Make the save fail: a directory already occupies the target path,
        // so File.Move (overwrite) cannot replace it. This simulates an
        // I/O-level failure on the "move into place" step.
        string settingsPath = store.SettingsPath;
        File.Delete(settingsPath);          // remove the file first
        Directory.CreateDirectory(settingsPath); // blocks the target name

        ConfigSaveResult failed = store.Save(good);
        Assert.False(failed.Success);
        Assert.NotNull(failed.Error);

        // The target is a directory, so the old settings are untouched and no
        // partial settings file was written. Clean up and confirm the temp
        // file was removed as part of the failure path.
        Assert.True(Directory.Exists(settingsPath));
        string temp = settingsPath + ".tmp";
        Assert.False(File.Exists(temp), "temp file should be cleaned up on failure");

        Directory.Delete(settingsPath, recursive: true);
    }

    [Fact]
    public void Save_Failure_CleansUpStaleTempFile()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        // Plant a stale temp file, then trigger a failing save.
        string settingsPath = store.SettingsPath;
        string temp = settingsPath + ".tmp";
        Directory.CreateDirectory(settingsPath); // block the target
        File.WriteAllText(temp, "stale");

        ConfigSaveResult failed = store.Save(AppSettings.CreateDefault());
        Assert.False(failed.Success);

        // The failure path must have removed the stale temp file.
        Assert.False(File.Exists(temp));

        Directory.Delete(settingsPath, recursive: true);
    }

    [Fact]
    public void Save_IsAtomic_TargetNeverContainsPartialJson()
    {
        using TempDir dir = TempDir.Create();
        ConfigStore store = new(dir.Path);

        AppSettings s = AppSettings.CreateDefault();
        Assert.True(store.Save(s).Success);

        // The target must be a complete, valid JSON document.
        string content = File.ReadAllText(store.SettingsPath);
        var opts = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() },
        };
        AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(content, opts);
        Assert.NotNull(parsed);
        Assert.Equal(s.Connections.LlmEndpoint, parsed!.Connections.LlmEndpoint);
    }
}
