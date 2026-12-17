# CloudJump — Design Document

**A native Windows voice-and-screen computer-use agent, clean-room built, model-agnostic, Qwen4-first.**

| | |
|---|---|
| Status | APPROVED for build (decisions resolved 2026-12-16) |
| Date | 2026-12-16 |
| Author | local-model---boss (Orchestrator) |
| Name | CloudJump |
| Target OS | Windows 11 (24H2+), x64 / ARM64 |
| License | Apache 2.0 |

---

## 1. Executive summary

CloudJump is a native Windows application that lets you talk or type to your computer and watch an AI agent click, type, scroll and navigate your apps for you — in the category OpenAI launched as **Skydive** (Dec 14, 2026) and the open-source community cloned as **Freefall**.

CloudJump differs from both in three ways:

1. **Windows-native from day one.** Skydive is macOS-only. Freefall's Windows support is an experimental CLI preview. CloudJump is built for Windows first: WinUI 3 tray app, overlay, task panel.
2. **Clean-room.** No code from Freefall or Skydive. We study their architectures and re-implement, which lets us ship an installer, updater and support model without license entanglement, and pick our own safety and provider architecture.
3. **Model-agnostic with a local-first default.** Any OpenAI-compatible endpoint can be the planner — with **Qwen4-35B running on your LAN as the reference deployment**, fully offline from the cloud. Voice stays on the machine via local whisper.cpp.

**Verdict (detailed in §13): this is a practical project.** The hard parts (Windows capture, UIA accessibility, input injection, safety hooks) are well-understood Win32 APIs with published patterns. Qwen4 is genuinely usable for this — not as fast as GPT-class realtime models, but usable, because the architecture can route most turns through *text + accessibility-tree* paths that take ~1.4 s instead of the ~12 s screenshot path. Phase 1 is scoped to be achievable with the current resources (this machine + FreeLLMAPI agents for boilerplate).

**Versioning:** v0.50 ships everything in the spec *except* MCP (core agent: capture, plan, act, voice, safety, UI). Incremental releases v0.51+ fix bugs and polish. v1.0 = MCP fully functional + all v0.50 features stable.

---

## 2. What we studied

### 2.1 OpenAI Skydive (closed source — features observed)

- Feature inside the ChatGPT desktop app, macOS, Apple silicon.
- Streams a **live video feed of the screen** + **microphone audio** to an OpenAI model in near real time ("10× faster than ChatGPT's agent" per launch coverage).
- Voice or typed instructions; you can **guide it while it works** (speak mid-task).
- Two behaviors: **acts** (clicks, types, navigates) or **points** (shows you where to click, never acts).
- Gated behind ChatGPT Pro ($100+/mo) / Business Premium seats.
- Privacy concerns raised at launch: whole-screen streaming to OpenAI servers.

### 2.2 Freefall (MIT, github.com/walidboulanouar/freefall)

Architecture worth stealing (ideas, not code):

- **Split brain/client**: a Python "brain" (planner loop, provider adapters, safety gate, decision model, task list) behind a **local WebSocket protocol** (`ws://127.0.0.1:8765/v1/session`, JSON envelopes + binary media frames with a 13-byte header; JSON-Schema-validated wire contract). Clients are thin: Swift macOS app, Rust Windows client, Rust Linux client.
- **Streaming everything**: change-gated screen frames (only send what changed, downscaled, timestamped); voice partial transcripts checked while you speak; planner writes **one command per line** and each line executes the moment it is complete.
- **Two-tier models**: a big *planner* model plans; a fast *decision* model answers bounded questions ("is this speech for me?", "is the step done?", "is this action risky?"). Freefall measured 736 ms vs 2,619 ms for the same judgment.
- **Four modes**: Dry-run (plans, posts nothing), Background (acts *inside* the target app via accessibility APIs; your pointer never moves), Drive (real mouse/keyboard), Guide (explains and points, never acts).
- **Safety in code, on your machine**: confirmation before send/delete/pay/credential entry; Esc-twice kill switch; user input = takeover (agent stops and releases held keys); password fields never read; no telemetry.
- **Instant commands** ("scroll down", "next tab", "press ctrl+t", "open Safari", "again") bypass the model entirely, ~1 ms.
- **Accessibility elements as `#N` references**: the target app's UIA tree is listed each turn; the model acts on element numbers instead of guessing pixels; the element is re-validated right before acting.
- Provider abstraction: `vendor:model` strings, thin HTTP clients, no vendor SDKs. Local models via Ollama / LM Studio / vLLM / any OpenAI-compatible server.
- Local STT: whisper.cpp server on 127.0.0.1 only (loopback enforced, no redirects, no proxy) — "voice stays on this Mac".
- MCP server so other agents can drive it.
- Their Windows client (Rust) is functional but preview-grade: Windows.Graphics.Capture, UIA (`IUIAutomation`), SendInput with per-character pacing and modifier guards, low-level hooks for Esc-twice/takeover, MSI packaging.

### 2.3 Our measured Qwen4 installation (facts, not hopes)

Probed 2026-12-16 against `http://192.168.5.70:8096/v1` (llama.cpp server):

| Property | Measured value |
|---|---|
| Model | Qwen4-35B-A3B-UD-Q4_K_XL (GGUF, ~36 GB) |
| Input modalities | **text, image, video** (declared + verified working) |
| Output | text only (no audio out — TTS must be separate/local) |
| Context | 131,072 tokens (1M trained) |
| Tool calling | **works** (native function-call JSON, 2.2 s turn) |
| JSON schema output | **works** (`response_format: json_schema`, strict) |
| Reasoning | hybrid: emits `reasoning_content`; controllable via `reasoning_effort` and `chat_template_kwargs.enable_thinking` |
| Text turn (no image) | ~1–2 s |
| Text turn, reasoning off | **0.4 s** |
| Screenshot turn (640×400) | 3–6 s |
| Screenshot turn (1280×800 realistic UI) | **12–19 s** (TTFT 11.5–12 s) |
| Text + UIA element list, no image | **1.4 s** |
| Server box | separate LAN host (192.168.5.70); this dev machine is a 16 GB i7-8665U laptop, no GPU |

**The decisive number:** turns *without* an image are ~8× faster than turns *with* one. The whole design is shaped around prefering the fast path.

---

## 3. Goals and non-goals

### Goals (v1)

1. Windows 11 native app: tray, push-to-talk voice, on-screen agent companion/overlay, task panel, settings.
2. Text input **and** voice input in phase 1 (voice = local whisper.cpp, offline).
3. Agent acts on the real desktop: click, type, press keys, scroll, drag, open apps/files/URLs — with Dry-run / Background / Drive / Guide modes.
4. **Any LLM**: OpenAI-compatible endpoint as the planner (Qwen4 on LAN is the reference; OpenAI/Anthropic/Gemini/OpenRouter adapters planned), plus a fast local decision path.
5. Safety equal to or better than Freefall's: confirmations, kill switch, takeover, password-field exclusion, dry-run default.
6. Distributable: signed MSI installer, auto-updater, onboarding, docs.
7. Local-first privacy option: Qwen4 + local Whisper ⇒ nothing leaves the LAN.

### Non-goals (v1)

- macOS / Linux clients (architecture keeps the door open; the brain is platform-neutral).
- Voice *output* conversation (text-on-screen replies in v1; optional local TTS later — Qwen4 has no audio output).
- Realtime multimodal streaming model (Gemini Live-style "one model hears+sees+acts continuously"). This is the hardest piece and needs provider support we don't have locally; revisit in v2.
- Mobile, browser-only versions.
- Gaming/anti-cheat-adjacent automation (excluded for safety and ToS reasons).

---

## 4. Product definition

### 4.1 Users and personas

- **Primary**: technical users on Windows 11 who want a local, private, model-agnostic computer agent (you, and everyone in Freefall's community).
- **Secondary**: teams wanting an on-prem agent (their own Qwen4/LM-Studio/vLLM box) for internal automation.

### 4.2 Core experience

1. Install MSI → first-run onboarding: pick model (default: scan LAN for an OpenAI-compatible endpoint; Qwen4 config pre-fillable), pick voice engine (download whisper.cpp model, ~250 MB–1.1 GB), grant permissions (screen capture consent, microphone), run **guided dry-run** (agent plans on your real screen, shows where it would act, clicks nothing).
2. Hold **Ctrl+Space** (push-to-talk), speak: "find the display settings and turn off HDR". Release. The companion shows Listening → Thinking → Working.
3. Agent works; confirmation pills appear for risky actions ("Send this email in 30 s — Cancel / Now"). **Esc twice** stops everything at any time. Touching mouse/keyboard in Drive mode = takeover.
4. Task panel lists running/finished tasks with per-step timeline and six-clock timing log (observation, transport, inference, dispatch, app response, feedback) — same observability idea as Freefall, JSONL on disk, `skyfall replay` prints it.

### 4.3 Feature matrix (parity check vs both sources)

| Feature | Skydive | Freefall | **CloudJump v0.50** |
|---|---|---|---|
| Voice control of the desktop | ✓ (cloud) | ✓ | **✓ (local STT)** |
| Typed control | ✓ | ✓ | **✓** |
| Live screen understanding | ✓ (video stream) | ✓ (frame stream) | **✓ (frame stream + UIA tree)** |
| Acts (click/type/scroll/drag) | ✓ | ✓ | **✓** |
| Points instead of acts (Guide) | ✓ | ✓ | **✓** |
| Background mode (pointer stays put) | — | ✓ | **✓** |
| Dry-run mode | — | ✓ | **✓** |
| Confirm before send/delete/pay/credentials | ? | ✓ | **✓ (in code)** |
| Esc-twice kill + takeover | ? | ✓ | **✓** |
| Password fields never read | ? | ✓ | **✓** |
| Any model / local model | ✗ | ✓ | **✓ (Qwen4 reference)** |
| Instant no-model commands | — | ✓ | **✓** |
| Streaming line-by-line execution | ✓ | ✓ | **✓** |
| Decision model tier | (internal) | ✓ | **✓ (local small model / heuristics)** |
| MCP server (other agents drive it) | ✗ | ✓ | **v1.0** (not v0.50) |
| Live realtime multimodal mode | ✓ | preview | v2 |
| Windows-native UI | ✗ (macOS) | preview CLI | **✓ (WinUI 3)** |
| Signed installer + updater | ✓ | ✗ | **✓** |
| Telemetry | ? | none | **none** |

---

## 5. System architecture

```
┌──────────────────────────── Windows 11 ────────────────────────────┐
│                                                                     │
│  CloudJump.exe (WinUI 3, C#/.NET 10)                                  │
│  ├─ Tray + overlay companion + task panel + settings                │
│  ├─ CaptureService   (Windows.Graphics.Capture, change-gated)       │
│  ├─ InputService     (SendInput + UIA patterns; paced typing)       │
│  ├─ AccessibilityService (IUIAutomation tree → #N elements)         │
│  ├─ VoiceService     (mic → whisper.cpp HTTP server, loopback only) │
│  ├─ SafetyService    (gate, confirmations, kill switch, hooks)      │
│  └─ BrainClient      (WebSocket, protocol v1)                       │
│            │ ws://127.0.0.1:8767/v1/session                         │
│            ▼                                                        │
│  CloudJump.Brain (process; C# or Python — see §6)                     │
│  ├─ PlannerLoop  (streaming, one action per line/tool-call)         │
│  ├─ ProviderLayer (OpenAI-compatible → Qwen4 default; adapters)     │
│  ├─ Decider      (fast judgments; small local model or heuristics)  │
│  ├─ InstantCmds  (no-model command grammar)                         │
│  ├─ TaskStore / Telemetry (JSONL, replay)                           │
│  └─ MCP server (v1.0)                                               │
└─────────────────────────────────────────────────────────────────────┘
            │ (planner traffic; screens stay on LAN)
            ▼
   Qwen4-35B llama.cpp server @ 192.168.5.70:8096  (reference)
   or any OpenAI-compatible endpoint (user's choice)
```

**Key decisions:**

- **D1 — Client/brain split, local WebSocket.** Same as Freefall's: the UI process streams frames/audio to a brain process over loopback; the brain owns planning, providers and the safety gate. Benefits: brain can run headless/on another machine later; UI can restart without losing a session; protocol is testable in isolation. Port 8767 (avoid colliding with Freefall's 8765 if both installed).
- **D2 — Clean-room, protocol-inspired.** We define our own wire schema (JSON Schema validated, like Freefall's) but write every line ourselves. No Freefall code, no Skydive artifacts. MIT-adjacent ideas (modes, safety gates, instant commands) are not copyrightable; we still avoid copying their text/structure verbatim where practical.
- **D3 — C#/.NET 10 for everything, brain included.** One language, one runtime, one repo. (Freefall uses Python brain + Swift/Rust clients; we trade their Python ecosystem for a single-toolchain Windows product. The brain is ~15 KB LOC of loop/provider/gate logic — C# is comfortable here, and WinUI already needs .NET.) Python remains supported *as a provider* story (users run their own llama.cpp/vLLM), not as our brain.
- **D4 — Frames are an optimization, not the source of truth.** The planner gets: (a) the target app's UIA element list (`#N` refs, re-validated before acting), (b) a downscaled screenshot *only when needed* (grounding, Guide mode, vision-only apps). This is the single biggest latency lever with Qwen4 (1.4 s vs 12 s — §2.3).
- **D5 — Local-first default.** Ship configured for: local Whisper STT + user's LAN/local LLM. Cloud providers are opt-in per provider with an explicit "what leaves your computer" screen (Freefall's best idea; keep it).

---

## 6. Components

### 6.1 CaptureService (C#, WinRT)

- `Windows.Graphics.Capture` monitor capture → D3D11 staging readback → downscale to ≤1920 wide → JPEG q75 (Freefall's Windows client proves this path works; we re-implement).
- **Change-gating**: hash each downscaled frame; send only if changed beyond threshold or >2 s old while a task is active. Timestamped frames.
- Multi-monitor aware; DPI-aware (per-monitor scale factor recorded with each frame so coordinates map correctly).
- **Private mode**: capture only the target app's windows, composite on black; refuse capture of processes that could contain other programs' content (Freefall refuses `WindowsTerminal` for the same reason — keep that rule).
- Exclude-list by process (e.g. password managers, banking apps) enforced *before* any frame is encoded.

### 6.2 AccessibilityService (C#, UIA)

- `IUIAutomation` on the target app: control-view subtree, cached; elements exported as `#N <role> "<name>"` lines each turn.
- Element re-validation immediately before acting (Freefall's rule: refuse if the element changed) — we compare runtime id + bounding rect.
- **Password exclusion**: `IsPasswordProperty` elements never appear in the tree, never acted on, values never read.
- Rect → screenshot-pixel mapping recorded per frame.

### 6.3 InputService (C#, Win32)

- **Background mode**: UIA patterns first (`InvokePattern`, `TogglePattern`, `SelectionItemPattern`, `ExpandCollapsePattern`, `ValuePattern.SetValue`, `SetFocus`); raw input posted to the target's own window (`WindowFromPoint` verified) as fallback. Pointer never moves.
- **Drive mode**: `SendInput` with every record tagged (`dwExtraInfo`) so we can distinguish our events from the user's; per-character typing with ~15 ms pacing (Freefall's Windows client found burst typing corrupts text on Win11 — keep the pacing and the 1,000-char line cap); modifier-guard (refuse to start if the user holds Shift/Ctrl/Alt/Win); punctuation via `VkKeyScanExW` on the foreground layout.
- **Hold/release tracking**: every held key/button is tracked and force-released on Esc-twice, takeover, or SendInput truncation.
- Elevated-window caveat documented (Windows won't deliver our hooks over an admin-focused window; we detect and warn).

### 6.4 SafetyService (C#, owns the gate)

- **Modes**: dry-run (default; plans and renders the companion at the target, posts nothing), background, drive (explicit opt-in in settings), guide (refuses every acting command in code).
- **Confirmation rules** (on by default, user-tunable): outbound messages/emails, deletes, purchases/payments, credential entry → countdown pill with Cancel/Now.
- **Kill switch**: low-level keyboard+mouse hooks (`WH_KEYBOARD_LL`/`WH_MOUSE_LL`) on a dedicated thread; Esc twice within 1 s = stop everything, release held input. Hook failure = fail-closed (session stops as if Esc pressed).
- **Takeover**: user mouse/keyboard activity during a command batch stops the batch (mode-dependent, as Freefall: not in background/guide), releases held keys.
- **Egress rule**: frames/audio go only to the configured provider(s); loopback-only for STT (no redirects, no proxy, no key); key scrubbing from error messages before logging.
- **No telemetry**, ever. Timing logs stay in `%LOCALAPPDATA%\CloudJump\runs\`.

### 6.5 VoiceService (C# + whisper.cpp)

- whisper.cpp built as a local HTTP server (OpenAI-compatible `/v1/audio/transcriptions`), spawned by CloudJump, bound to 127.0.0.1 only. **Both models ship as download options** (user's decision 2026-12-16): `whisper small` (~250 MB, 99 languages, faster on CPU — default) and `whisper turbo` (~1.1 GB, better accuracy — offered in Settings). Models downloaded on first run from Hugging Face pinned to a revision + SHA-256 (Freefall's distribution pattern; faster-whisper/Parakeet ONNX as future options).
- Push-to-talk: mic opens only while Ctrl+Space is held; partial transcripts streamed to the brain; brain's decider checks "is this for me?" on completion.
- STT language selectable; planner told how to read the user (Freefall's `--stt-language` idea).
- Fallback: cloud STT adapters (OpenAI etc.) behind the same "what leaves your computer" consent.

### 6.6 Brain — PlannerLoop (C#)

- Session = one task. Inputs: instant-command match → else planner turn.
- Planner prompt includes: task text, mode, target app, UIA element list, latest frame (when vision is enabled for the turn), recent action results.
- **Streaming execution**: Qwen4 supports native tool-calling; we use tool calls (`click`, `type`, `press`, `scroll`, `drag`, `open`, `wait`, `inspect`, `done`) *and* a line-mode fallback for non-tool models. Each completed tool call/line is dispatched the moment it arrives (Freefall's line-by-line idea).
- **Reasoning control**: planner turns use `reasoning_effort: "none"` or `enable_thinking: false` by default (measured 0.4 s vs 1.9 s on text turns; on image turns the win is smaller but real), with a "deep think" toggle that raises the reasoning budget for hard steps.
- Six-clock telemetry per action → JSONL; `skyfall replay` / `skyfall bench`.
- Task list: add/activate/done; long multi-step work stays in one session with fresh frames each turn.

### 6.7 Brain — Decider (C#)

Bounded questions only (is-this-speech-for-me, is-step-done, is-this-risky, is-plan-stale), answered by, in order of preference:

1. **Small local model** on the user's inference box (e.g. Qwen3.5-4B already running on 192.168.5.70:8091 in this environment — a perfect decider candidate; or any ≤8B model), JSON-schema-constrained.
2. **Structured output from the planner provider** (`response_format: json_schema` — verified working on Qwen4).
3. **Offline heuristics** (regex/keyword risk rules) as the floor — safety gate never depends on a model being available.

Measured note: Qwen4 JSON-schema decisions took 7 s *with* reasoning; with `reasoning_effort: none` this should drop to ~1–2 s (to be verified in implementation; if not, the 4B decider wins).

### 6.8 Brain — InstantCmds (C#)

No-model grammar, matched before any provider call (~1 ms): scroll up/down N, next/prev tab, zoom in/out, press KEY, click/double/right-click at pointer, type "…", open <app|folder|url|mailto:>, again/a little more (repeat last scroll, 15 s window). Same safety gate and modes as everything else.

### 6.9 ProviderLayer (C#)

- `vendor:model` strings, thin HTTP clients, no SDKs.
- v1: `openai-compatible:` (covers llama.cpp/Qwen4, vLLM, LM Studio, Ollama), `openai:`, plus the decider/STT slots.
- v1.x: `anthropic:`, `gemini:`, `openrouter:`.
- Vision-capability detection per model (query `/v1/models` capabilities; Qwen4 reports `multimodal` — verified) so the planner knows when frames are even usable.
- Keys from env or Windows Credential Manager (DPAPI-protected at rest); never in files/logs; scrubbed from errors.

### 6.10 UI (WinUI 3, C#)

- **Tray app** with status flyout (what's shared with whom, while active — Freefall's menu-bar idea).
- **Companion overlay**: small animated agent that follows the cursor in idle, rings with voice level while listening, shimmer while thinking, flies-with-trail while working, amber paused, shakes on error, lands-and-verifies on done. (State machine, not Freefall's art.)
- **Task panel**: running tasks, step timeline, confirmation pills, Stop.
- **Settings**: models (planner/decider/STT), modes, safety toggles, privacy (whole screen vs one app), exclusions, shortcuts, language.
- **Onboarding**: 6 steps — permissions → model pick → key/endpoint → voice model download → privacy screen → guided dry-run.
- Keyboard-first: Ctrl+Space PTT, Esc×2 stop, mode switch hotkeys.

### 6.11 Packaging and updates

- **MSI** (WiX v5) via GitHub Actions; x64 + ARM64.
- **Update**: MSIX or MSI + a small updater service checking a GitHub release feed (Ed25519-signed manifest); self-update with user consent.
- Code signing: OV/EV cert when budget allows; until then, SmartScreen warnings documented with SHA-256 verification steps (Freefall's install.sh pattern, adapted: PowerShell one-liner that verifies checksum before install).
- Crash-safe: brain supervised by the app; restarts clean; sessions are dry-run after a crash.

### 6.12 Versioning and release plan

| Version | Contents |
|---|---|
| **v0.50** | Everything in this spec **except MCP**: capture, planner loop, providers, instant commands, decider, all four modes, safety core, voice (local Whisper), WinUI 3 shell, onboarding, MSI installer, updater, docs, benchmarks. |
| **v0.51 – v0.9x** | Bug fixes, polish, provider additions, performance work. Each release: changelog + signed manifest. |
| **v1.0** | **MCP server fully functional** (other agents drive CloudJump through the same safety gate) + everything from v0.50 stable. |
| v2.0 (future) | Realtime live mode research, more platforms if ever. |

---

## 7. Wire protocol (our own, Freefall-inspired)

- One WebSocket per session: `ws://127.0.0.1:8767/v1/session`.
- Text frames: JSON envelope `{type, id, session, ts, data}`; binary frames: media with a small header (kind, seq, ts, width, height).
- Event kinds (v1): `session.hello/capabilities`, `frame.push`, `audio.push`, `task.start/status/done`, `plan.line` / `tool.call`, `act.request` / `act.result`, `confirm.request` / `confirm.response`, `decide.request/response`, `mode.set`, `stop`, `error`, `telemetry.tick`.
- Validated by JSON Schema in CI on both sides (the lesson from Freefall's `test_protocol_spec.py`: unknown fields rejected, every example tested on every implementation).
- Modes enum: `dry-run` (default), `background`, `drive`, `guide`. Capabilities advertised by client: `capture.full`, `capture.private`, `uia`, `draw`, `voice.ptt`.

---

## 8. Making Qwen4 usable — the latency design

Measured (§2.3): screenshot turns 12–19 s; text+UIA turns 1.4 s; tool calls 2.2 s. Design responses:

1. **UIA-first planning (D4).** Most desktop tasks (find field, type, press button, toggle setting) are solvable from the element list alone → ~1.5 s turns. Screenshots are requested only for: grounding clicks in vision-only apps (games, canvas apps, some Electron apps), Guide-mode pointing, and verification ("did the dialog open?").
2. **Reasoning budget control.** Default `reasoning_effort: none` for action turns; "deep think" escalation per step for hard ones. (Verified: works on our server.)
3. **Instant commands** for the long tail of micro-tasks (no model call at all).
4. **Streaming dispatch**: first click runs while the model writes the second.
5. **Small decider model** (4B-class, already on the LAN box) for the yes/no traffic that would otherwise hit the 35B planner.
6. **Frame economy**: change-gated, downscaled (≤1920 w), JPEG; vision turns capped at ~1 fps while idle-talking; frames cached per turn.
7. **Expectation setting in UI**: the task panel shows a live phase indicator ("planning… 8 s") so latency reads as work, not hangs. Benchmark harness (`skyfall bench`) reports p50/p95 per path so we keep measuring.

**Honest usability forecast with Qwen4-35B (detail in §13):** simple UIA-solvable tasks feel responsive (1–3 s per step); vision-dependent tasks feel slow but workable (10–20 s per step); multi-step tasks of 5–15 steps complete in 1–5 minutes. That is *usable* — comparable to what Freefall reports with cloud models — provided we never let it Drive-mode through a vision-only maze.

---

## 9. Safety and privacy model (summary)

Everything in §6.4 plus:

- Dry-run is the default everywhere, including after crashes and updater restarts.
- The confirmation gate is **client-side code**, not a model opinion; the decider can only *add* caution, never remove a confirmation.
- Private mode: only the chosen app's windows are captured and read; everything else is masked black before any frame leaves the process.
- Password/secure fields: never in the UIA tree, never acted on, values never read (Freefall's rule).
- STT loopback-enforced; cloud STT explicit opt-in with consent screen.
- "What leaves your computer" screen lists provider(s), what data, how often — shown at first run and in tray while active.
- No telemetry, no analytics, no crash reporting without explicit opt-in (and crash reports would be local-only by default).

---

## 10. Development plan

### Phase 0 — Foundation (≈1 week)
Repo, CI (build+test on Windows runner), .NET 10 SDK install, WinUI 3 app skeleton (tray + empty window), protocol schema + validators, logging, settings store. **Exit:** app installs, tray works, CI green.

### Phase 1 — Dry-run brain on a real screen (≈2 weeks)
CaptureService (full-screen, change-gated), BrainClient WebSocket, PlannerLoop with `openai-compatible:` provider, instant-command grammar, dry-run executor (companion at target, posts nothing), Qwen4 wired as default planner with reasoning-off. **Exit:** typed task → correct dry-run plan on this machine against Qwen4, replay log produced.

### Phase 2 — Real action, safety core (≈2–3 weeks)
UIA tree export + `#N` acting, Background mode (UIA patterns + posted input), InputService Drive mode with pacing/guards, SafetyService (gate, confirmations, Esc×2 hooks, takeover), confirm pills in UI. **Exit:** background-mode task completes in Notepad/Settings end-to-end; kill switch verified; drive mode verified with takeover.

### Phase 3 — Voice (≈1–2 weeks)
whisper.cpp integration (download, loopback server, PTT hotkey), partial transcripts, decider for "is this for me", STT language setting. **Exit:** voice task end-to-end offline (Qwen4 + whisper, no internet).

### Phase 4 — Product polish (≈2 weeks)
Guide mode, private mode, task panel timeline, onboarding flow, MSI packaging + checksum install script, updater stub, docs (README, privacy, security), benchmark harness. **Exit:** installer works on a clean Win11 VM; onboarding reaches dry-run without hand-holding.

### Phase 5 (v1.0)
MCP server (fully functional — the v1.0 milestone), signed builds, ARM64, optional local TTS, v2 realtime mode research.

### Resource plan (current resources: this laptop + FreeLLMAPI agents)

| Work | Who | Notes |
|---|---|---|
| Architecture, protocol, safety logic, review | Orchestrator (me) | high-trust core |
| Boilerplate: WinUI scaffolding, provider adapters, packaging scripts, tests | FreeLLMAPI-1/-2 agents | small scoped tasks; **every claim verified by re-reading + re-running** (calibration note in memory) |
| Latency/grounding experiments | Orchestrator + Qwen4 probes | measurement-driven |
| Riskiest unknowns first | Phase 1 does capture+Qwen4 loop early | kill the project fast if unusable |

Chunking rule (from calibration): no agent task larger than ~1 file-cluster or ~300 LOC of change; always verify.

---

## 11. Testing strategy

- **Offline unit tests** for: protocol schema (both sides), instant-command grammar, safety gate rules, element re-validation, telemetry.
- **Fake backends**: `fake:` provider (scripted planner), fake capture (fixture PNGs), fake input (recorded events) — the whole loop testable with no screen, no mic, no injection (Freefall's discipline; it's the right discipline).
- **Fixture app**: small WPF/WinUI test app with known controls for end-to-end background-mode tests (their `FixtureApp` idea).
- **Live tests** (gated, manual): real capture + Qwen4 on this machine; benchmark script reporting p50/p95 per path.
- CI: GitHub Actions windows-latest; protocol tests + unit tests on every PR.

---

## 12. Licensing and attribution

- **CloudJump: Apache 2.0** — patent grant matters for an input-injecting agent; cleaner for a distributable product than MIT.
- Clean-room: no Freefall/Skydive code in the repo. Where a design idea is shared (modes, safety gates, instant commands, loopback STT), it's implemented from the public problem statement; we do not copy Freefall's text, file structure, or code. A `NOTICE`/`ATTRIBUTION.md` credits both projects as inspiration (community norm, also protects us if anyone claims otherwise).
- Third-party components with their own licenses, all permissive: whisper.cpp (MIT), WinUI 3 (MIT), WiX (MS-Licensed), ONNX Runtime (MIT) if used. Model licenses (Qwen4 GGUF, whisper models) are the *user's* responsibility at download time — shown on the download screen.

---

## 13. Feasibility verdict and Qwen4 usability assessment

### Is this practical with current resources? **Yes, with eyes open.**

**In favor:**
- The hard Windows problems (Graphics.Capture, UIA, SendInput pacing, low-level hooks) are **solved problems with published patterns** — Freefall's Rust Windows client alone proves every piece works on Win11; we're re-implementing known APIs, not inventing.
- The brain is small and model-agnostic; Qwen4 already speaks the two protocols that matter (chat + tools, JSON schema) — verified live.
- C#/.NET 10 + WinUI 3 is a mature, well-documented stack; winget can install the SDK on this machine (no SDK present today — Phase 0 task).
- Delegation works: boilerplate to FreeLLMAPI agents with mandatory verification; the safety-critical core stays with the orchestrator.
- The distribution burden (MSI, updater, docs) is real but bounded — it's the main extra cost vs Freefall's "build from source" model.

**Against / risks:**
- **This dev machine is weak** (16 GB RAM, no GPU, 28 GB free disk): fine for building C# and running tests, but all model work goes over LAN to 192.168.5.70 — development latency is network-bound, and the 35B box is shared.
- **Qwen4 is a reasoning model at Q4 quant**: 12–19 s vision turns are the ceiling of the experience; some users will compare to Skydive's near-realtime feel and be disappointed. Mitigation is §8 (UIA-first), but vision-heavy apps will always feel slow.
- **Clean-room cost**: we re-earn everything Freefall already fixed (typing corruption on Win11, elevated-window hook limits, burst-typing bugs). Their public issue tracker is our free map — we should read it before writing InputService.
- **One-maintainer risk** if the agents under-deliver; mitigated by phase gates (each phase ends in something demonstrable; abort criteria defined below).
- **Scope creep** toward Skydive's realtime live mode is the biggest schedule risk — it's explicitly v2.

**Abort/pivot criteria:** if after Phase 1 the Qwen4 planner loop cannot produce reliable dry-run plans on real apps (e.g. <50% of 20 scripted tasks planned correctly), pause and reconsider the planner model (smaller/faster primary + Qwen4 as deep planner) before building Phase 2.

### How usable is it against our Qwen4? **Usable today for the right tasks; not yet for realtime.**

- **Responsive (1–4 s/step):** anything solvable from the UIA tree — most Win32/WPF/UWP apps, browsers' chrome (tabs, address bar, menus), settings apps, file dialogs. This is the majority of everyday automation.
- **Workable but slow (10–20 s/step):** vision-grounded clicks, unusual apps, Guide-mode pointing. Fine for "set this up while I make coffee", bad for "do it while I watch".
- **Not usable (v1):** anything needing sub-second closed-loop control (games, high-FPS tools), voice *conversation* (no audio-out model locally), true realtime live mode (needs a realtime multimodal provider we don't run).
- **Privacy win is real and unique here:** Qwen4 on LAN + local Whisper = a computer agent where **nothing leaves the building** — the exact concern Skydive's launch coverage raised. That's the product's headline.
- Expected improvement path: a faster non-reasoning planner (or Qwen4 with vision turns capped) + the 4B decider keeps the fast path fast; if the LAN box gains a GPU or a second inference node appears, vision turns improve for free (same code).

**Bottom line:** build it. Phase 0+1 are ~3 weeks of part-time effort and end in a demonstrable dry-run agent on your real screen driven by Qwen4 — that's the cheapest possible truth serum for both the architecture and the model's usability.

---

## 14. Resolved decisions

1. **Name: CloudJump** (chosen by user, 2026-12-16).
2. **License: Apache 2.0** (patent grant matters for an input-injecting agent).
3. **Brain language: C# everywhere** — single toolchain, best Windows integration, self-contained packaging. No Python brain.
4. **Whisper STT: ship both models** — `small` (250 MB) as default, `turbo` (1.1 GB) offered in Settings for better accuracy. Both run locally on the client machine via whisper.cpp (loopback-only).
5. **Versioning:** v0.50 = full spec minus MCP; v0.51+ = bugfixes/polish; **v1.0 = MCP fully functional**.
6. **Updater:** GitHub releases with Ed25519-signed manifest.
7. **GitHub connection:** to be set up at Phase 0 start (repo, PAT, CI).
8. **.NET 10 LTS** (updated 2026-12-17 from .NET 9: .NET 9 reached end-of-support May 2026; .NET 10 is LTS, supported to Nov 2028). SDK 10.0.405 installed on the dev machine.

---

*End of design document v0.1 — prepared 2026-12-16 after studying OpenAI Skydive launch coverage, the Freefall repository (README, protocol spec, Windows client source, comparison docs), and live probes of the Qwen4-35B endpoint at 192.168.5.70:8096.*