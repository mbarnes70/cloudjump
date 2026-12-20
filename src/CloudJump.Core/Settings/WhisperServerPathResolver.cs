namespace CloudJump.Core.Settings;

/// <summary>
/// Resolves the whisper.cpp server executable path for machines where the
/// installer placed whisper at its canonical per-user location
/// (%LOCALAPPDATA%\CloudJump\whisper\whisper-server.exe).
/// </summary>
/// <remarks>
/// Deterministic and pure: no persistence, no process side effects. The
/// local-app-data root is injectable so tests never touch the real
/// %LOCALAPPDATA% (per the Core.Tests convention in TempDir).
/// </remarks>
public static class WhisperServerPathResolver
{
    /// <summary>
    /// Resolution rule: a non-blank configured path always wins, trimmed.
    /// A blank configured value falls back to the canonical install path
    /// when that file exists; otherwise it stays empty, which leaves voice
    /// in the existing "voice: unavailable" path — a machine without whisper
    /// gets a clean status, never a crash and never a fabricated path.
    /// </summary>
    /// <param name="configuredPath">The persisted setting value (may be null/blank).</param>
    /// <param name="localAppDataRoot">
    /// Root under which the canonical layout is looked up; defaults to the
    /// machine's %LOCALAPPDATA%. Inject a temp dir in tests.
    /// </param>
    public static string Resolve(string? configuredPath, string? localAppDataRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return configuredPath.Trim();

        var canonical = CanonicalServerPath(localAppDataRoot);
        return File.Exists(canonical) ? canonical : string.Empty;
    }

    /// <summary>
    /// The canonical server path under the given local-app-data root
    /// (the machine's %LOCALAPPDATA% when omitted).
    /// </summary>
    public static string CanonicalServerPath(string? localAppDataRoot = null)
    {
        var root = localAppDataRoot
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(new[]
        {
            root,
            "CloudJump",
            "whisper",
            "whisper-server.exe",
        });
    }
}
