namespace CloudJump.Core.Settings;

/// <summary>
/// Typed application settings for CloudJump. Persisted as JSON under the user's
/// application-data directory. All secret material is referenced by environment
/// variable NAME only — the key value itself is never stored here.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Connection settings for external services (LLM, TTS).</summary>
    public ConnectionSettings Connections { get; set; } = new();

    /// <summary>Session-mode settings.</summary>
    public ModeSettings Mode { get; set; } = new();

    /// <summary>Voice (local STT) settings.</summary>
    public VoiceSettings Voice { get; set; } = new();

    /// <summary>General/UI settings.</summary>
    public GeneralSettings General { get; set; } = new();

    /// <summary>
    /// Whether to check for app updates. Default false (stub only; no automatic install).
    /// </summary>
    public bool UpdateCheckEnabled { get; set; }

    /// <summary>
    /// Creates a settings object with every default applied.
    /// </summary>
    public static AppSettings CreateDefault() => new();

    /// <summary>
    /// Creates a copy of this settings object.
    /// </summary>
    public AppSettings Clone() => new()
    {
        Connections = Connections.Clone(),
        Mode = Mode.Clone(),
        Voice = Voice.Clone(),
        General = General.Clone(),
        UpdateCheckEnabled = UpdateCheckEnabled,
    };
}
