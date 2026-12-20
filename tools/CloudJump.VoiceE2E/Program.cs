// Voice e2e harness (orchestrator tool, NOT shipped): drives the REAL
// VoiceSession + WhisperServerManager + WhisperSttClient against the installed
// whisper-server, using a FakeMicCapture (pre-loaded with a generated-speech
// WAV) and a fake keyboard to trigger Ctrl+Space push-to-talk. Proves the
// whole P2-38 path: PTT held -> capture -> start server -> transcribe ->
// for-me gate -> transcript out. Never touches the real mic or the GUI.

using CloudJump.Brain.Decider;
using CloudJump.Voice;

var modelPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "CloudJump", "models", "ggml-small.bin");
var exePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "CloudJump", "whisper", "whisper-server.exe");
var wavPath = Path.Combine(Path.GetTempPath(), "cj_e2e_speech.wav");

if (!File.Exists(modelPath) || !File.Exists(exePath) || !File.Exists(wavPath))
{
    Console.Error.WriteLine($"MISSING prerequisite: model={File.Exists(modelPath)} exe={File.Exists(exePath)} wav={File.Exists(wavPath)}");
    return 2;
}

// Config: local whisper on a fixed test port, English. BaseUrl is derived from Port.
// ServerArguments is built the same way VoiceComposition.TryCreate does it (P2-38).
var config = new VoiceConfig
{
    ServerExecutablePath = exePath,
    Port = 8179,
    ModelPath = modelPath,
    Language = "en",
    StartupTimeoutSeconds = 90,
    // The test WAV says "Open the calculator and type 1 + 1." Use a wake word
    // present in that transcript so the for-me gate admits it (proves the
    // wake-word gate -> TranscriptReady path). PTT release flips IsActive off,
    // so the wake word is the reliable gate in the release-triggered flow.
    WakeWord = "calculator",
    ServerArguments = WhisperServerManager.BuildServerArguments(modelPath, 8179),
};

// Fake mic pre-loaded with the speech WAV (as one captured chunk).
byte[] wav = File.ReadAllBytes(wavPath);
var mic = new FakeMicCapture(new[] { new ReadOnlyMemory<byte>(wav) });

var manager = new WhisperServerManager(config);
manager.Crashed += (_, e) => Console.WriteLine($"[e2e] SERVER CRASHED exit={e.ExitCode}\n{e.LastOutput}");
var stt = new WhisperSttClient(manager, LoopbackHttpClientFactory.Create(manager.BaseUrl), modelPath);
var decider = new HeuristicDecider();

string? capturedTranscript = null;
string? gateResult = null;

// Fake keyboard: raise Ctrl+Space down/up to drive the PTT state machine.
var keys = new FakeKeyboard();
var ptt = new PushToTalkController(keys);

var session = new VoiceSession(mic, stt, decider, ptt, config);

// Capture the transcript the session produces.
session.TranscriptReady += t =>
{
    capturedTranscript = t;
    Console.WriteLine($"[e2e] TranscriptReady: {t}");
};
session.TranscriptDiscarded += reason =>
{
    gateResult = $"discarded:{reason}";
    Console.WriteLine($"[e2e] TranscriptDiscarded: {reason}");
};

try
{
    Console.WriteLine("[e2e] starting server via WhisperSttClient auto-start path...");
    // Prime the server (this is exactly what TranscribeAsync does via the manager).
    if (!await manager.StartAsync(CancellationToken.None))
    {
        Console.Error.WriteLine("[e2e] FAIL: server did not become ready");
        return 3;
    }
    Console.WriteLine("[e2e] server ready");

    // --- Direct STT probe: isolate the transcription path from the session ---
    try
    {
        var probe = await stt.TranscribeAsync(new ReadOnlyMemory<byte>(wav),
            new SttOptions { Language = "en" }, CancellationToken.None);
        Console.WriteLine($"[e2e] DIRECT-PROBE transcript: {probe.Text}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[e2e] DIRECT-PROBE FAILED: {ex.GetType().Name}: {ex.Message}");
    }

    Console.WriteLine("[e2e] PTT held (Ctrl+Space down)...");
    keys.Feed(PushToTalkController.VkControl, true);
    keys.Feed(PushToTalkController.VkSpace, true);
    await Task.Delay(300); // let the session open capture
    // Feed the pre-loaded speech chunk while the mic is "capturing".
    mic.SimulateCapture();
    Console.WriteLine("[e2e] audio chunk fed to session");

    // Release PTT — this is what triggers VoiceSession.ProcessReleasedAsync
    // (capture -> transcribe -> for-me gate). The wake word in the transcript
    // admits it regardless of IsActive (which release flips off).
    Console.WriteLine("[e2e] PTT released (Ctrl+Space up)...");
    keys.Feed(PushToTalkController.VkSpace, false);
    keys.Feed(PushToTalkController.VkControl, false);

    // Wait for the session to finish capture -> transcribe -> gate.
    var deadline = DateTime.UtcNow.AddSeconds(120);
    while (capturedTranscript is null && gateResult is null && DateTime.UtcNow < deadline)
    {
        await Task.Delay(500);
    }

    if (capturedTranscript is null)
    {
        Console.Error.WriteLine($"[e2e] FAIL: no transcript within timeout (gate={gateResult ?? "none"})");
        return 4;
    }

    Console.WriteLine($"[e2e] PASS transcript: {capturedTranscript}");
    return 0;
}
finally
{
    session.Dispose();
    ptt.Dispose();
    await manager.DisposeAsync();
    Console.WriteLine("[e2e] cleaned up");
}

/// <summary>Fake IKeyboardEventSource that lets the harness push key events.</summary>
sealed class FakeKeyboard : IKeyboardEventSource
{
    public event Action<KeyEvent>? KeyEventObserved;
    public void Feed(uint vk, bool down) =>
        KeyEventObserved?.Invoke(new KeyEvent(vk, down, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
}