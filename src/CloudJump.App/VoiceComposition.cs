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
    private readonly IDisposable? _keyboardSource;
    private bool _disposed;

    /// <summary>The composed session, or null when voice is unavailable.</summary>
    public VoiceSession? Session => _session;

    /// <summary>The push-to-talk controller (also usable standalone for hotkey UI).</summary>
    public PushToTalkController Ptt => _ptt;

    /// <summary>
    /// Why voice could not be composed (null on success). May also be set by
    /// <see cref="StartServerAsync"/> when the local server fails to start.
    /// </summary>
    public string? Error { get; private set; }

    private VoiceComposition(
        VoiceSession? session,
        WhisperServerManager? serverManager,
        WinrtMicCapture? mic,
        PushToTalkController ptt,
        string? error,
        IDisposable? keyboardSource = null)
    {
        _session = session;
        _serverManager = serverManager;
        _mic = mic;
        _ptt = ptt;
        _keyboardSource = keyboardSource;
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

        // 2. The whisper server executable must be configured. TryCreate
        //    itself never spawns a process: P2-38 starts the server via
        //    <see cref="StartServerAsync"/>, which the App calls before any
        //    transcription is relied on (fail-closed on failure).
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

        // 3. Model file: resolved from the catalog cache (the exact location
        //    ModelDownloader installs into). PTT can only transcribe when the
        //    server loads this model, so fail closed with a clear reason when
        //    the selected model's file is missing from the expected location.
        var modelPath = ResolveModelPath(settings);
        if (modelPath is null)
        {
            return Fail(
                keyboardSource,
                $"Whisper model not found: {ExpectedModelPath(settings)}. Use the 'Download Voice Model' button in Settings → Voice to install the selected model before enabling voice.");
        }

        // Scale startup timeout by model size: small (487MB) → 60s, turbo (1.6GB) → 180s.
        // On slow VMs, loading 487MB can exceed 30s; turbo is 3.3× larger.
        var isTurbo = settings.Voice.Model == WhisperModel.Turbo;
        var startupTimeout = isTurbo ? 180 : 60;

        var config = new VoiceConfig
        {
            ServerExecutablePath = serverExe,
            // P2-38: real launch arguments (was string.Empty) — the server is
            // bound to the loopback port parsed from the endpoint above and
            // serves the exact inference path WhisperSttClient posts to.
            ServerArguments = WhisperServerManager.BuildServerArguments(modelPath, port),
            Port = port,
            ModelPath = modelPath,
            Language = string.IsNullOrWhiteSpace(voice.SttLanguage)
                ? SttLanguages.Auto
                : voice.SttLanguage.Trim(),
            WakeWord = string.IsNullOrWhiteSpace(voice.WakeWord)
                ? VoiceDefaults.WakeWord
                : voice.WakeWord.Trim(),
            StartupTimeoutSeconds = startupTimeout,
        };

        // 4. Compose. Any exception here is a configuration problem, not a
        //    crash: report it and keep the app usable.
        WhisperServerManager? manager = null;
        WinrtMicCapture? mic = null;
        PushToTalkController ptt;
        var effectiveKeyboardSource = keyboardSource;
        IDisposable? ownedKeyboardSource = null;
        bool hookStarted = false;
        try
        {
            // CJ-PTT-FIX: the production keyboard source must have its low-level
            // hook INSTALLED (TryStart), not merely constructed — the controller
            // constructor only subscribes to events. Fail closed when the hook
            // cannot be installed: a silently-dead Ctrl+Space hotkey is worse
            // than an honest "voice: unavailable".
            if (effectiveKeyboardSource is null)
            {
                ownedKeyboardSource = new Win32KeyboardEventSource();
                effectiveKeyboardSource = (Win32KeyboardEventSource)ownedKeyboardSource;
            }
            if (effectiveKeyboardSource is Win32KeyboardEventSource win32Source)
            {
                if (!win32Source.TryStart(out string? hookError))
                {
                    ownedKeyboardSource?.Dispose();
                    return Fail(null, $"Keyboard hook could not be installed — push-to-talk is unavailable: {hookError}");
                }
                hookStarted = true;
            }
            // RM-0.2.0: the PttHotkey setting is now read here (it used to be
            // persisted but never read). An invalid combination fails closed
            // to the documented default Ctrl+Space with a BootLog line.
            var pttCombo = ResolvePttHotkey(voice.PttHotkey);
            ptt = new PushToTalkController(effectiveKeyboardSource, pttCombo);
            BootLog.Info(
                $"[voice] push-to-talk hotkey: {pttCombo.Description}" +
                " (the keyboard hook is installed once at startup — changing the hotkey takes effect after the app restarts).");
            manager = new WhisperServerManager(config);
            var stt = new WhisperSttClient(manager, LoopbackHttpClientFactory.Create(config.BaseUrl), modelPath);
            mic = new WinrtMicCapture();
            var session = new VoiceSession(
                mic,
                stt,
                decider ?? new HeuristicDecider(),
                ptt,
                config);
            return new VoiceComposition(session, manager, mic, ptt, null,
                hookStarted ? ownedKeyboardSource : null);
        }
        catch (Exception ex)
        {
            // CJ-CR-6 F4: no sync-over-async. TryCreate is sync and must stay
            // responsive, so dispose the half-built manager in the background
            // (logged fire-and-forget) and dispose the mic synchronously.
            if (manager is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await manager.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception disposeEx)
                    {
                        BootLog.Info($"[voice] server manager dispose failed during composition cleanup: {disposeEx.GetType().Name}: {disposeEx.Message}");
                    }
                });
            }

            mic?.Dispose();
            // Only dispose the keyboard source if we own it (i.e., TryStart
            // succeeded and we created it); otherwise it is the caller's.
            if (hookStarted)
            {
                ownedKeyboardSource?.Dispose();
                ownedKeyboardSource = null;
            }
            return Fail(keyboardSource, $"Voice could not start: {ex.Message}");
        }
    }

    /// <summary>
    /// RM-0.2.0: resolves the <c>VoiceSettings.PttHotkey</c> string into a
    /// <see cref="PttHotkeyCombo"/>. Fail-closed: an unset/empty value uses
    /// the default silently; a non-empty value that does not parse falls back
    /// to the default Ctrl+Space and logs the parse failure to BootLog, so a
    /// broken setting can never leave push-to-talk dead or on an unintended
    /// key. The hook is installed once at startup — hotkey changes require an
    /// app restart (documented here and in the startup BootLog line).
    /// </summary>
    internal static PttHotkeyCombo ResolvePttHotkey(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return PttHotkeyCombo.Default;
        }

        if (PttHotkeyCombo.TryParse(configured, out var combo, out var error))
        {
            return combo;
        }

        BootLog.Info(
            $"[voice] PttHotkey '{configured.Trim()}' is invalid ({error}); " +
            "failing closed to the default Ctrl+Space. Fix or clear the PttHotkey value in settings.json to change it.");
        return PttHotkeyCombo.Default;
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
    /// The per-user model cache path for the selected whisper model — the exact
    /// location <see cref="ModelDownloader"/> installs into
    /// (%LOCALAPPDATA%\CloudJump\models\&lt;catalog file name&gt;).
    /// </summary>
    internal static string ExpectedModelPath(AppSettings settings)
    {
        var key = settings.Voice.Model == WhisperModel.Turbo ? "turbo" : "small";
        foreach (var info in WhisperModelCatalog.All)
        {
            if (!string.Equals(info.Key, key, StringComparison.OrdinalIgnoreCase))
                continue;
            // P2-38 fix: the downloader installs under the catalog's FileName
            // (ggml-*.bin), NOT under "key + extension" (small.bin) — the old
            // lookup missed an installed model and PTT could never start.
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudJump", "models", info.FileName);
        }
        return string.Empty;
    }

    /// <summary>
    /// Resolves the selected whisper model's GGML file from the per-user model
    /// cache. Returns null when the model has not been downloaded yet;
    /// <see cref="ExpectedModelPath"/> names where to put it.
    /// </summary>
    internal static string? ResolveModelPath(AppSettings settings)
    {
        var candidate = ExpectedModelPath(settings);
        return candidate.Length > 0 && File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// P2-38: starts the local whisper server (idempotent — a no-op when it is
    /// already ready) and waits for the health endpoint to answer or the
    /// startup timeout to elapse. Fail-closed: on failure <see cref="Error"/>
    /// carries the reason and false is returned; this call never hangs.
    /// Returns false without erroring when voice could not be composed.
    /// </summary>
    public async Task<bool> StartServerAsync(CancellationToken cancellationToken = default)
    {
        if (_serverManager is null)
        {
            return false;
        }

        if (await _serverManager.StartAsync(cancellationToken).ConfigureAwait(false))
        {
            Error = null;
            return true;
        }

        // Use the manager's detailed diagnostics (process exit code, stderr tail,
        // missing VC++ runtime, etc.) instead of the generic timeout message.
        Error = _serverManager.LastStartFailure ?? "Whisper server did not become ready within the startup timeout.";
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _session?.Dispose();
        _mic?.Dispose();
        _ptt.Dispose();
        _keyboardSource?.Dispose();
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