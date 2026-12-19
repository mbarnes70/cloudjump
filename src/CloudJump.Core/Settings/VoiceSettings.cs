namespace CloudJump.Core.Settings;

/// <summary>Valid local Whisper STT models.</summary>
public enum WhisperModel
{
    /// <summary>~250 MB, faster on CPU, 99 languages. Default.</summary>
    Small,
    /// <summary>~1.1 GB, better accuracy.</summary>
    Turbo
}

/// <summary>
/// Voice settings: local whisper.cpp STT. The STT server is bound to loopback only.
/// </summary>
public sealed class VoiceSettings
{
    /// <summary>Whisper model to use.</summary>
    public WhisperModel Model { get; set; } = WhisperModel.Small;

    /// <summary>
    /// Push-to-talk hotkey, as a human-readable description (e.g. "Ctrl+Space").
    /// Default is the design's PTT combination.
    /// </summary>
    public string PttHotkey { get; set; } = "Ctrl+Space";

    /// <summary>
    /// STT language code (e.g. "en", "de"). Empty/whitespace means "auto-detect".
    /// </summary>
    public string SttLanguage { get; set; } = "";

    /// <summary>Endpoint of the local whisper.cpp server. Loopback default.</summary>
    public string SttEndpoint { get; set; } = "http://127.0.0.1:8080/v1";

    /// <summary>
    /// Full path to the whisper.cpp server executable (e.g. whisper-server.exe).
    /// Empty = voice disabled. The app never auto-launches it.
    /// </summary>
    public string ServerExecutablePath { get; set; } = "";

    /// <summary>
    /// Wake word phrase for the "is this for me?" decider. Empty in PTT mode
    /// (every held-key utterance is intentional, so no keyword gate).
    /// </summary>
    public string WakeWord { get; set; } = "";

    public VoiceSettings Clone() => new()
    {
        Model = Model,
        PttHotkey = PttHotkey,
        SttLanguage = SttLanguage,
        SttEndpoint = SttEndpoint,
        ServerExecutablePath = ServerExecutablePath,
        WakeWord = WakeWord,
    };
}
