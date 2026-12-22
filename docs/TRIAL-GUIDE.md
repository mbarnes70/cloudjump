# CloudJump Trial Guide — First Run

Welcome to your CloudJump trial! This guide walks you through the first launch and basic operation.

## What is CloudJump?

CloudJump is a native Windows 11 "computer use" agent: you speak or type a task, and CloudJump plans it and executes it on your screen using UI Automation. Capture and audio stay on your machine; planning runs against the LLM endpoint you configure (the default **fake** provider is fully offline). The app operates in **DryRun mode by default** (plans only, no real input); **Background mode executes real actions**, and **Drive mode** (direct mouse/keyboard control) requires an explicit opt-in checkbox in Settings. A **kill switch** (Esc×2) stops everything instantly.

## Install

Run the latest x64 MSI from the project owner: `CloudJump-0.1.0-x64.msi`. The MSI installs per-user (no admin rights needed) to `%LOCALAPPDATA%\Programs\CloudJump`. Verify the SHA-256 if downloaded separately.

## First Launch & Onboarding

1. Double-click the Start menu shortcut (or run `CloudJump.App.exe`)
2. The "Welcome to CloudJump" dialog opens automatically
3. Click **Next** through the three steps:
   - Step 1: What CloudJump does (privacy + DryRun default)
   - Step 2: Planner settings — endpoint/model are pre-filled for the fake demo provider
   - Step 3: Privacy & first dry-run — click **Finish**
4. The task input is seeded with "Open Notepad and type Hello"
5. The Settings expander opens automatically
6. A dry-run session starts automatically — you’ll see the step timeline populate

## Setting Up an LLM Provider Endpoint

For a real agent (not the fake demo), you need an OpenAI-compatible API endpoint and model:

1. In Settings, change **Provider** from `fake` to `openai-compatible`
2. Enter your endpoint URL (e.g. `http://127.0.0.1:8080/v1` for a local server, or your LAN endpoint)
3. Enter the model name (whatever your endpoint serves)
4. Click outside the fields to save; the settings file is at `%APPDATA%\CloudJump\settings.json`
5. Press **Run** to test the connection

*For a trial endpoint, ask the project owner.*

## Voice (Speech-to-Text)

CloudJump includes push-to-talk voice input via local whisper.cpp.

1. In Settings → Voice, click **Download Voice Server**
2. The app downloads the official whisper.cpp release, verifies SHA-256, and extracts to `%LOCALAPPDATA%\CloudJump\whisper\`
3. Click **Download Voice Model**
4. The app downloads the selected Whisper model (default: `ggml-small.bin`, ~487 MB) from the pinned Hugging Face source, verifies SHA-256, and places it at `%LOCALAPPDATA%\CloudJump\models\ggml-small.bin`. Progress is shown in the Voice status label. On failure, a clear error message appears with the reason (network, checksum mismatch, etc.).
5. After the model downloads (status shows "model: installed"), click **Enable Voice** (or press `Ctrl+Space` to push-to-talk)

## First Command — Background Mode Example

1. In the drop-down (top-left), change **Session Mode** from `DryRun` to `Background`
2. In the task input, type: `open notepad and type hello world`
3. Press **Run**
4. What to expect:
   - Phase label shows "Planning...", then "Executing..."
   - Timeline shows each step (open → type #0 → done)
   - Replay log saved at `%LOCALAPPDATA%\CloudJump\replay\session_YYYYMMDD_HHMMSS.jsonl`
5. Try the kill switch: press **Esc** twice quickly — the session stops immediately

## Known Limitations

- **Input tiers**: Background mode already performs real clicks/typing (into the focused app) with no extra opt-in. The Settings **"Drive Opt-In"** checkbox only unlocks **Drive mode** (direct mouse/keyboard control of any window) — off by default.
- **Scroll, drag, open actions not supported**: these formally descoped for v1 (see `docs/DECISIONS-2026-12-22.md`) — the agent will fail on these actions with an error
- **Updater is a stub**: no automatic updates yet
- **MSI signing pending**: SmartScreen may warn on install; verify SHA-256 if concerned

## Where Data Lives

| Data | Location |
|------|----------|
| Settings (JSON) | `%APPDATA%\CloudJump\settings.json` |
| Whisper server | `%LOCALAPPDATA%\CloudJump\whisper\` |
| Whisper model cache | `%LOCALAPPDATA%\CloudJump\models\` |
| Replay logs | `%LOCALAPPDATA%\CloudJump\replay\` |
| App executable | `%LOCALAPPDATA%\Programs\CloudJump\` |

## Safety Model in Brief

- **Kill switch**: Press Escape twice to stop everything instantly
- **DryRun default**: the app starts in DryRun (plans only); switching to Background executes real input
- **Confirmation pills**: Risky actions require explicit "Now" click
- **Capture exclusions are user-managed:** add process names you never want
  captured (stored in `%LOCALAPPDATA%\CloudJump\capture_exclusions.json`). The
  list is **empty by default** — add your terminal/editor/sensitive apps yourself.
- **Network:** capture and audio stay on your machine, but **planning sends your
  task prompt to the LLM endpoint you configure** (local or remote — pick a local
  endpoint for sensitive work). Server/model files download over HTTPS from
  pinned, hash-verified sources.

---

Have questions? Check `docs/ONBOARDING.md` for technical details or reach out to the project maintainer.