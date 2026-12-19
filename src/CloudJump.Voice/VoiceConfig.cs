using System.Net;

namespace CloudJump.Voice;

/// <summary>Reasons a voice config can be rejected before anything is spawned.</summary>
public enum VoiceConfigError
{
    None,
    MissingExecutablePath,
    NonLoopbackAddress,
    NotHttp,
    InvalidPort,
}

/// <summary>
/// Everything the voice harness needs: where the whisper.cpp server executable
/// lives, what arguments it takes, which loopback port it must serve on, and the
/// STT language. Nothing here is hard-coded — the App owns the real values
/// (DESIGN.md §6.5: "the executable path + args come from config").
/// </summary>
public sealed record VoiceConfig
{
    /// <summary>Full path to the whisper.cpp server executable (e.g. whisper-server.exe).</summary>
    public string ServerExecutablePath { get; init; } = string.Empty;

    /// <summary>Argument string passed to the server executable verbatim.</summary>
    public string ServerArguments { get; init; } = string.Empty;

    /// <summary>Loopback port the server listens on. Must be in the dynamic/private range.</summary>
    public int Port { get; init; } = 8178;

    /// <summary>Path to the local whisper GGML model file passed to the server.</summary>
    public string ModelPath { get; init; } = string.Empty;

    /// <summary>
    /// STT language as an ISO-639-1 code ("en", "de", ...) or "auto" to let
    /// whisper detect. Selectable per DESIGN.md §6.5.
    /// </summary>
    public string Language { get; init; } = SttLanguages.Auto;

    /// <summary>The wake word phrase for the decider to detect if speech is addressed to the agent.</summary>
    public string WakeWord { get; init; } = string.Empty;

    /// <summary>Seconds to poll the health endpoint before giving up.</summary>
    public int StartupTimeoutSeconds { get; init; } = 30;

    /// <summary>The base URL this config produces — always loopback HTTP.</summary>
    public Uri BaseUrl => new($"http://{IPAddress.Loopback}:{Port}");

    /// <summary>Validates the config. Returns the first problem found, if any.</summary>
    public VoiceConfigError Validate()
    {
        if (string.IsNullOrWhiteSpace(ServerExecutablePath))
        {
            return VoiceConfigError.MissingExecutablePath;
        }

        if (Port is < 1 or > 65535)
        {
            return VoiceConfigError.InvalidPort;
        }

        if (BaseUrl.Scheme != Uri.UriSchemeHttp)
        {
            return VoiceConfigError.NotHttp;
        }

        if (!LoopbackGuard.IsLoopback(BaseUrl))
        {
            return VoiceConfigError.NonLoopbackAddress;
        }

        return VoiceConfigError.None;
    }
}

/// <summary>Well-known STT language values.</summary>
public static class SttLanguages
{
    /// <summary>Let whisper auto-detect the language.</summary>
    public const string Auto = "auto";
}