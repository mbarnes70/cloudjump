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
    /// Download destination directory for the voice-server download button
    /// (FB-16a): where whisper-server.exe should be placed. Never null or
    /// empty. A non-blank configured path wins (same rule as <see cref="Resolve"/>);
    /// when it resolves to no directory — a fresh install with an empty box, or
    /// a bare filename without a directory component — it falls back to the
    /// canonical install location, so a download always has a deterministic
    /// home instead of crashing on <c>Directory.CreateDirectory(null)</c>.
    /// </summary>
    /// <param name="configuredPath">The persisted setting value (may be null/blank).</param>
    /// <param name="localAppDataRoot">
    /// Root under which the canonical layout is looked up; defaults to the
    /// machine's %LOCALAPPDATA%. Inject a temp dir in tests.
    /// </param>
    public static string ResolveDownloadDirectory(string? configuredPath, string? localAppDataRoot = null)
    {
        // Mirror Resolve(): a non-blank configured path always wins.
        string? dir = Path.GetDirectoryName(Resolve(configuredPath, localAppDataRoot));

        // Empty configured value on a fresh machine (Resolve returns string.Empty
        // because the canonical exe does not exist yet), or a bare filename with
        // no directory component, yields no usable directory — fall back to the
        // canonical install location. The canonical path always carries at least
        // one directory component, so this can never be null or empty.
        if (dir is null || dir.Length == 0)
            dir = Path.GetDirectoryName(CanonicalServerPath(localAppDataRoot))!;

        return dir;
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
