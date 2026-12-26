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
    /// Resolution rule (check order is fixed and documented — FB-16b-A):
    /// 1. A non-blank configured path always wins, trimmed, even if the
    ///    file is missing.
    /// 2. A blank configured value falls back to the canonical install
    ///    path (%LOCALAPPDATA%\CloudJump\whisper) when that file exists.
    /// 3. Then the bundled path (the MSI-shipped copy, injected by the App
    ///    layer — see 4) is used when that file exists. A user-updated
    ///    download in the canonical dir therefore beats the shipped copy.
    /// If no candidate exists, the result stays empty, which leaves voice
    /// in the existing "voice: unavailable" path — a machine without
    /// whisper gets a clean status, never a crash and never a fabricated
    /// path (P2-40 contract intact).
    /// </summary>
    /// <param name="configuredPath">The persisted setting value (may be null/blank).</param>
    /// <param name="localAppDataRoot">
    /// Root under which the canonical layout is looked up; defaults to the
    /// machine's %LOCALAPPDATA%. Inject a temp dir in tests.
    /// </param>
    /// <param name="bundledPath">
    /// FB-16b-A: full path of the MSI-bundled server
    /// (<c>AppContext.BaseDirectory\whisper\whisper-server.exe</c>), computed
    /// by the App layer and injected here (Core stays pure — it never
    /// inspects its own base directory). Optional and defaulting to null:
    /// a blank value is ignored, so all pre-FB-16b call sites behave
    /// exactly as before.
    /// </param>
    public static string Resolve(
        string? configuredPath,
        string? localAppDataRoot = null,
        string? bundledPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return configuredPath.Trim();

        var canonical = CanonicalServerPath(localAppDataRoot);
        if (File.Exists(canonical))
            return canonical;

        if (!string.IsNullOrWhiteSpace(bundledPath) && File.Exists(bundledPath))
            return bundledPath;

        return string.Empty;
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
