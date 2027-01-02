// D1 (t_d7ddaa4b): shared, testable helpers for the user-facing
// "Reset app data" affordance. Uninstall-time cleanup is implemented in the
// WiX installer (packaging/Product.wxs); this class serves the in-app reset.
#nullable enable
namespace CloudJump.App;

using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Locations of CloudJump's user-data directories and a best-effort
/// recursive delete for the "Reset app data" command (MainWindow).
///
/// Dirs (mirrors the WiX uninstall cleanup):
///   - %APPDATA%\CloudJump     — settings.json, boot log, capture exclusions
///   - %LOCALAPPDATA%\CloudJump — models, replay, runs, caches
/// Deleting both removes settings.json, which makes MainWindow.IsFirstRun()
/// true on the next launch — i.e. the onboarding tour shows again.
/// </summary>
public static class UserDataReset
{
    public static string RoamingDataDir()
    {
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }

        return Path.Combine(appData, "CloudJump");
    }

    public static string LocalDataDir()
    {
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return Path.Combine(localAppData, "CloudJump");
    }

    /// <summary>All user-data dirs the "Reset app data" command deletes.</summary>
    public static IReadOnlyList<string> DataDirs()
        => new[] { RoamingDataDir(), LocalDataDir() };

    /// <summary>
    /// Recursively deletes the given directories, best effort. Locked or
    /// undeletable entries are skipped (the directories themselves are not
    /// force-created afterwards) — the restart that follows re-reads settings
    /// from whatever survives, and a fresh profile yields first-run onboarding.
    /// Returns the paths that were fully removed.
    /// </summary>
    public static IReadOnlyList<string> DeleteDataDirs(IEnumerable<string>? dirs = null)
    {
        var removed = new List<string>();
        foreach (var dir in dirs ?? DataDirs())
        {
            if (dir.Length < 4 || !Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                removed.Add(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Runtime.InteropServices.ExternalException)
            {
                // Read-only file, in-use handle, ... — leave it; restart will
                // still come up, just possibly not as a fresh profile.
                _ = ex;
            }
        }

        return removed;
    }
}
