# CloudJump — Privacy

## What data is processed

CloudJump processes three kinds of data while you use it:

1. **Screen captures** — images of your screen, used to build the UI element
   tree the planner reasons over.
2. **Voice audio** — microphone recordings while you hold push-to-talk,
   transcribed locally to text.
3. **UI element data** — names, bounding rectangles, and control types of
   on-screen elements.

## Where the data goes

**Nowhere.** All processing is local:

- Screen capture and element inspection run on this machine.
- Speech recognition runs against a whisper.cpp server on 127.0.0.1.
- Planning runs against a Qwen4 model on a server you control on your LAN
  (or another local endpoint you configure).

There is **no telemetry** in the current build: no analytics, no crash
reporting, no usage data sent anywhere.

## Network activity

The only network activity is **user-initiated model downloads**: whisper.cpp
model files are fetched once from HuggingFace, pinned by version and verified
with SHA-256 checksums before use. After that, normal operation requires no
internet access at all.

## User controls

- **Capture exclusions** — exclude specific windows or apps from being
  captured or inspected.
- **Dry-run mode (default)** — the agent replays its plan without touching
  your machine; real action is opt-in.
- **Kill switch** — Escape twice stops everything instantly.
- **Confirmation pills** — risky actions require explicit confirmation.

## Honest limitations

- Screen content may contain sensitive information (passwords in view,
  personal messages, etc.) even when nothing is stored. Exclusions help, but
  they are a mitigation, not a guarantee.
- Voice audio is transient (discarded after transcription) but is processed
  by a local model — treat your microphone environment as you would for any
  local speech tool.
- This is a pre-release project; the privacy posture above describes the
  current build and may change.