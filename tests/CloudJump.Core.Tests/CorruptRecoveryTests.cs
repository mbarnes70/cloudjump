using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;
using CloudJump.Core.Settings;

namespace CloudJump.Core.Tests;

public class CorruptRecoveryTests
{
    [Fact]
    public void Load_GarbageJson_RenamesToCorrupt_AndReturnsDefaults()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(settingsPath, "this is { not valid json ][");
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.CorruptRecovered, result.Status);
        Assert.NotNull(result.CorruptFilePath);

        // Original file is gone...
        Assert.False(File.Exists(settingsPath));
        // ...and has been preserved as .corrupt next to it.
        string corrupt = settingsPath + ".corrupt";
        Assert.True(File.Exists(corrupt));
        Assert.Equal("this is { not valid json ][", File.ReadAllText(corrupt));

        // Returned settings are the defaults.
        AppSettings d = AppSettings.CreateDefault();
        Assert.Equal(d.Connections.LlmEndpoint, result.Settings.Connections.LlmEndpoint);
        Assert.Equal(d.Mode.DefaultMode, result.Settings.Mode.DefaultMode);
    }

    [Fact]
    public void Load_NullDocument_IsTreatedAsCorrupt()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(settingsPath, "null");
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.CorruptRecovered, result.Status);
        Assert.True(File.Exists(settingsPath + ".corrupt"));
        Assert.False(File.Exists(settingsPath));
    }

    [Fact]
    public void Load_ArrayDocument_IsTreatedAsCorrupt()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(settingsPath, "[1,2,3]");
        ConfigStore store = new(dir.Path);

        ConfigLoadResult result = store.Load();

        Assert.Equal(ConfigLoadStatus.CorruptRecovered, result.Status);
        Assert.True(File.Exists(settingsPath + ".corrupt"));
    }

    [Fact]
    public void Load_NewSaveAfterCorruptRestoresNormalOperation()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(settingsPath, "corrupted");
        ConfigStore store = new(dir.Path);

        _ = store.Load(); // recovers, leaves a .corrupt snapshot

        AppSettings s = AppSettings.CreateDefault();
        s.Connections.LlmModel = "recovered";
        ConfigSaveResult saved = store.Save(s);
        Assert.True(saved.Success, saved.Error);

        ConfigLoadResult reloaded = store.Load();
        Assert.Equal(ConfigLoadStatus.Loaded, reloaded.Status);
        Assert.Equal("recovered", reloaded.Settings.Connections.LlmModel);
    }

    [Fact]
    public void Load_SecondCorruptFile_KeepsNewestSnapshot()
    {
        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        ConfigStore store = new(dir.Path);

        File.WriteAllText(settingsPath, "corrupt-one");
        _ = store.Load();
        string corrupt = settingsPath + ".corrupt";
        Assert.Equal("corrupt-one", File.ReadAllText(corrupt));

        File.WriteAllText(settingsPath, "corrupt-two");
        _ = store.Load();
        // The newest corrupt snapshot is what remains.
        Assert.Equal("corrupt-two", File.ReadAllText(corrupt));
    }

    [Fact]
    public void Load_UnauthorizedAccessException_ReturnsDefaults()
    {
        // P2-2: ConfigStore "never throws" contract must hold even on access denial.
        // This test is Windows-only; on other platforms it skips.
        if (!OperatingSystem.IsWindows())
            return; // Skip on non-Windows

        using TempDir dir = TempDir.Create();
        string settingsPath = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(settingsPath, "{\"Mode\":{\"DefaultMode\":\"Drive\"}}");

        // Attempt to deny read access to the current user.
        // This works on Windows when run as the file's owner; may throw on non-Windows.
        try
        {
            var fileInfo = new FileInfo(settingsPath);
            var security = fileInfo.GetAccessControl();
            IdentityReference currentUser = WindowsIdentity.GetCurrent().Owner!;

            // Deny read access for the current user.
            var rule = new FileSystemAccessRule(currentUser, FileSystemRights.Read, AccessControlType.Deny);
            security.AddAccessRule(rule);
            fileInfo.SetAccessControl(security);
        }
        catch (PlatformNotSupportedException)
        {
            // Running on non-Windows; skip the test.
            return;
        }
        catch (UnauthorizedAccessException)
        {
            // Cannot modify ACLs (e.g., not running as owner); skip the test.
            return;
        }

        ConfigStore store = new(dir.Path);
        ConfigLoadResult result = store.Load();

        // The contract: Load never throws; returns defaults on unreadable file.
        Assert.Equal(ConfigLoadStatus.Defaults, result.Status);
        Assert.Equal(SessionMode.DryRun, result.Settings.Mode.DefaultMode);
    }
}