/// <summary>
/// Tests for t_d7ddaa4b (User#1 D1 / "Reset app data"): the UserDataReset
/// helper behind Settings → Onboarding &amp; data → "Reset app data…".
/// Deleting the user-data dirs removes settings.json, which makes
/// MainWindow.IsFirstRun() true on the next launch (onboarding shows again).
/// </summary>
namespace CloudJump.App.Tests;

using CloudJump.App;
using Xunit;

public class UserDataResetTests
{
    [Fact]
    public void DeleteDataDirs_RemovesPopulatedDirectoryTree_Recursively()
    {
        var root = Path.Combine(Path.GetTempPath(), "cj-userdatareset", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = Path.Combine(root, "settings.json");
            var nested = Path.Combine(root, "runs", "session_1");
            Directory.CreateDirectory(nested);
            File.WriteAllText(settings, "{}");
            File.WriteAllText(Path.Combine(nested, "log.txt"), "x");

            var removed = UserDataReset.DeleteDataDirs(new[] { root });

            Assert.Single(removed);
            Assert.Equal(root, removed[0]);
            Assert.False(Directory.Exists(root), "user-data dir should be fully deleted");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* already gone */ }
        }
    }

    [Fact]
    public void DeleteDataDirs_MissingDirectories_AreSkipped()
    {
        var missing = Path.Combine(Path.GetTempPath(), "cj-userdatareset", Guid.NewGuid().ToString("N"));

        var removed = UserDataReset.DeleteDataDirs(new[] { missing });

        Assert.Empty(removed);
    }

    [Fact]
    public void DataDirs_EndsWithCloudJumpDirectories()
    {
        var dirs = UserDataReset.DataDirs();

        Assert.Equal(2, dirs.Count);
        Assert.EndsWith(Path.Combine("CloudJump"), dirs[0]);
        Assert.EndsWith(Path.Combine("CloudJump"), dirs[1]);
        Assert.NotEqual(dirs[0], dirs[1]); // roaming vs. local side
    }
}
