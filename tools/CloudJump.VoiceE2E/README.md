# CloudJump.VoiceE2E

Orchestrator/diagnostic tool (NOT shipped in the MSI). Proves the full voice
pipeline end-to-end against the **installed** whisper-server, without a real
microphone and without the GUI.

## What it proves
Drives the real composition — `WhisperServerManager` (P2-38 arg building +
server start) → `WhisperSttClient` → `VoiceSession` → `HeuristicDecider`
for-me gate — using:
- a `FakeMicCapture` pre-loaded with a generated-speech WAV, and
- a fake `IKeyboardEventSource` that raises Ctrl+Space to trigger push-to-talk.

Flow: start server → PTT held → feed audio → PTT released → session
transcribes → wake-word gate → `TranscriptReady`. Prints `PASS transcript: …`
on success.

## Prerequisites (installed by the orchestrator)
- `%LOCALAPPDATA%\CloudJump\whisper\whisper-server.exe`
- `%LOCALAPPDATA%\CloudJump\models\ggml-small.bin`
- `%TEMP%\cj_e2e_speech.wav` (16 kHz 16-bit mono speech; regenerate with SAPI if
  missing — see docs/HANDOFF-2026-12-19.md).

## Run
```
dotnet run --project tools/CloudJump.VoiceE2E -c Release
```
Exit 0 = PASS (transcript printed). Non-zero = a stage failed; the harness also
runs a direct STT probe first to isolate server/STT issues from session issues.

## Notes
- Uses port 8179 (test port) so it never collides with the app's 8178.
- The wake word is set to a word present in the test WAV so the gate admits it;
  PTT release flips `IsActive` off, so the wake word is the reliable gate in the
  release-triggered flow.
- Never touches the real mic, the GUI, or any window it did not start.