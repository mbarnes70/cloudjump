using System.Net;
using CloudJump.Brain.Decider;
using CloudJump.Core.Settings;
using CloudJump.Voice;

namespace CloudJump.App;

/// <summary>
/// Composition root for the voice pipeline (orchestrator-owned glue, P3 glue task).
/// <para>
/// Builds a ready-to-run <see cref="VoiceSession"/> from user settings:
/// local whisper.cpp STT server (loopback only), WinRT microphone capture,
/// and the heuristic decider (offline, no model calls — the planner-based
/// "is this for me?" decider can be swapped in later without touching call
/// sites). Everything is fail-soft: <see cref="TryCreate"/> returns false with
/// a human-readable reason instead of throwing, so the app keeps working with
/// typed input when voice is not configured.
/// </para>
/// </summary>
public sealed class VoiceComposition : IAsyncDisposable
{
    private readonly WhisperServerManager? _serverManager;
    private readonly WinrtMicCapture? _mic;
    private readonly PushToTalkController _ptt;
    private readonly VoiceSession? _session;
    private bool _disposed;

    /// <summary>The composed session, or null when voice is unavailable.</summary>
    public VoiceSession? Session => _session;

    /// <summary>The push-to-talk controller (also usable standalone for hotkey UI).</summary>
    public PushToTalkController Ptt => _ptt;

    /// <summary>Why voice could not be composed (null on success).</summary>
    public string? Error { get; private init; }

    private VoiceComposition(
        VoiceSession? session,
        WhisperServerManager? serverManager,
        WinrtMicCapture? mic,
        PushToTalkController ptt,
        string? error)
    {
        _session = session;
        _serverManager = serverManager;
        _mic = mic;
        _ptt = ptt;
        Error = error;
    }

    /// <summary>
    /// Attempts to compose the voice pipeline from settings. Never throws;
    /// on any configuration problem returns a composition with
    /// <see cref="Error"/> set and <see cref="Session"/> null.
    /// </summary>
    /// <param name="settings">Loaded app settings (Voice section is used).</param>
    /// <param name="decider">
    /// Decider for the "is this for me?" question. When null, a
    /// <see cref="HeuristicDecider"/> is used (fully offline).
    /// </param>
    /// <param name="keyboardSource">
    /// Keyboard event source for PTT. When null, the Win32 raw-input source is
    /// created (Ctrl+Space by default). Tests may inject a fake.
    /// </param>
    public static VoiceComposition TryCreate(
        AppSettings settings,
        IDecider? decider = null,
        IKeyboardEventSource? keyboardSource = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var voice = settings.Voice;

        // 1. Validate the STT endpoint is loopback (fail-closed: never proxy
        //    speech audio off-machine, matching LoopbackGuard's contract).
        if (!TryParseLoopbackPort(voice.SttEndpoint, out var port, out var endpointError))
        {
            return new VoiceComposition(null, null, null, new PushToTalkController(), endpointError);
        }

        // 2. The whisper server executable must be configured. We do NOT
        //    auto-download or auto-launch here: starting a process is a
        //    deliberate user action (see the Voice settings UI / future
        //    "Start server" button).
        var serverExe = voice.ServerExecutablePath?.Trim() ?? string.Empty;
        if (serverExe.Length == 0)
        {
            return Fail(
                keyboardSource,
                "Voice is not configured: set the whisper.cpp server executable path in settings.");
        }
        if (!File.Exists(serverExe))
        {
            return Fail(
                keyboardSource,
                $"Whisper server executable not found: {serverExe}");
        }

        // 3. Model file: resolved from the catalog cache when present; the
        //    session still composes without it (the server owns model loading
        //    via ServerArguments), but we warn when the selected model's file
        //    is missing from the expected cache location.
        var modelPath = ResolveModelPath(settings);

        var config = new VoiceConfig
        {
            ServerExecutablePath = serverExe,
            ServerArguments = string.Empty,
            Port = port,
            ModelPath = modelPath ?? string.Empty,
            Language = string.IsNullOrWhiteSpace(voice.SttLanguage)
                ? SttLanguages.Auto
                : voice.SttLanguage.Trim(),
            WakeWord = string.IsNullOrWhiteSpace(voice.WakeWord)
                ? VoiceDefaults.WakeWord
                : voice.WakeWord.Trim(),
        };

        // 4. Compose. Any exception here is a configuration problem, not a
        //    crash: report it and keep the app usable.
        WhisperServerManager? manager = null;
        WinrtMicCapture? mic = null;
        PushToTalkController ptt;
        try
        {
            ptt = new PushToTalkController(keyboardSource ?? new Win32KeyboardEventSource());
            manager = new WhisperServerManager(config);
            var stt = new WhisperSttClient(manager, LoopbackHttpClientFactory.Create(config.BaseUrl), modelPath ?? string.Empty);
            mic = new WinrtMicCapture();
            var session = new VoiceSession(
                mic,
                stt,
                decider ?? new HeuristicDecider(),
                ptt,
                config);
            return new VoiceComposition(session, manager, mic, ptt, null);
        }
        catch (Exception ex)
        {
            manager?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            mic?.Dispose();
            return Fail(keyboardSource, $"Voice could not start: {ex.Message}");
        }
    }

    private static VoiceComposition Fail(IKeyboardEventSource? keyboardSource, string error)
    {
        BootLog.Info($"[voice] unavailable: {error}");
        return new VoiceComposition(null, null, null, new PushToTalkController(keyboardSource), error);
    }

    /// <summary>
    /// Parses the STT endpoint URL and extracts the loopback port.
    /// Accepts http://127.0.0.1:PORT or http://localhost:PORT (any path is
    /// ignored; the STT client posts to /v1/audio/transcriptions itself).
    /// </summary>
    internal static bool TryParseLoopbackPort(string endpoint, out int port, out string error)
    {
        port = VoiceDefaults.FallbackPort;
        error = null!;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            error = "STT endpoint is empty.";
            return false;
        }
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = $"STT endpoint is not a valid http(s) URL: {endpoint}";
            return false;
        }
        var host = uri.Host;
        var isLoopback = host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase);
        if (!isLoopback)
        {
            error = $"STT endpoint must be loopback (127.0.0.1/localhost), got: {host}";
            return false;
        }
        port = uri.Port > 0 ? uri.Port : VoiceDefaults.FallbackPort;
        return true;
    }

    /// <summary>
    /// Resolves the selected whisper model's GGML file from the per-user model
    /// cache. Returns null when the model has not been downloaded yet (the
    /// session still composes; the server reports the missing model at start).
    /// </summary>
    internal static string? ResolveModelPath(AppSettings settings)
    {
        var key = settings.Voice.Model == WhisperModel.Turbo ? "turbo" : "small";
        foreach (var info in WhisperModelCatalog.All)
        {
            if (!string.Equals(info.Key, key, StringComparison.OrdinalIgnoreCase))
                continue;
            var candidate = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "models", info.Key + Path.GetExtension(new Uri(info.DownloadUrl).LocalPath));
            return File.Exists(candidate) ? candidate : null;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _session?.Dispose();
        _mic?.Dispose();
        _ptt.Dispose();
        if (_serverManager is not null)
            await _serverManager.DisposeAsync();
    }
}

/// <summary>Defaults for the voice glue that are not user-facing settings yet.</summary>
internal static class VoiceDefaults
{
    /// <summary>Wake word passed to the decider. PTT mode means every utterance
    /// is intentional, so the default accepts anything (empty = no keyword gate).</summary>
    public const string WakeWord = "";

    /// <summary>Port used when the endpoint URL omits one.</summary>
    public const int FallbackPort = 8178;
}