# CloudJump — Combined Remediation Plan (DRAFT, pending user decisions)

**Date:** 2027-01-01 · **Build under test:** 0.2.2 (`0.2.2+7cba596`), clean-installed on VM 192.168.5.79
**Inputs:** (A) user's clean-install field report, (B) Antigravity/Gemini code review @ `1c5c0af` (v0.2.1) — `Downloads/cloudjump_code_review.md`
**Publish status:** ON HOLD (user: "not ready to publish yet"). No release actions.

---

## Part A — User-reported issues, triaged against VM logs + source

### A1. Onboarding/tour did not re-show after clean install  →  ROOT CAUSE CONFIRMED
- `IsFirstRun()` (MainWindow.xaml.cs:1336) = `!File.Exists(BasePath/settings.json)`.
- VM probe: `C:\Users\Mike\AppData\Roaming\CloudJump\settings.json` **EXISTS** (996 bytes). Uninstall does **not** delete `%APPDATA%`/`%LOCALAPPDATA%` user data (models, replay, runs, settings all survived — model file dated 12/31, replays back to 12/21).
- So the app correctly sees existing settings → not first-run → no tour. **Not a code bug; "clean install" didn't clean user data.**
- Fix is a product decision (see D1). Manual tour trigger already exists (`OnOnboardingClicked`).

### A2. Voice-server "Test" button never shows green  →  PARTIALLY DIAGNOSED, needs live re-test
- The dedicated **STT "Test"** button (Settings→Voice, `TestSttEndpointButton`) probes `/health` then a transcription probe → green dot + `voice: healthy`.
- boot.log `[stt-test]` timeline:
  - 12/31 16:55 → "not healthy: no response (is the server running?)" (server not started)
  - 12/31 23:55 → "auto-start failed: exit code -1073741515" (= 0xC0000135, the runtime-DLL bug, since fixed)
  - **01/01 10:46:30 → "auto-started and transcription OK"** (0.2.2 fix works; backend healthy)
  - **01/01 11:43 session → ZERO `[stt-test]` lines.** Only `[voice] push-to-talk hotkey` at 11:44:29 (= "Enable Voice" ran and auto-started the server).
- VM probe right now: whisper-server **healthy** (`/health` → HTTP 200 `{"status":"ok"}`), correct model on cmdline, all runtime DLLs present.
- Conclusion: **the STT Test button was never clicked in the latest session**, so the dot was never exercised. The user likely clicked "Enable Voice" (server starts, but that does **not** run the health test / set the dot green) and/or the Connection "Test" (which failed — see A2b).
- **A2b (related):** settings `Connections.LastTestResults` shows `TtsStatus: Failed, "Server returned 404"` at 11:44:04. `TtsEndpoint` is set to `http://127.0.0.1:8080/v1` — the whisper **STT** server, which does not serve TTS → 404. No TTS-output feature was found in source. So the Connection test shows red on a TTS endpoint that isn't a real target.
- Likely fixes: (1) "Enable Voice" should also run the health check and set the dot; (2) don't fail/​show-red the Connection test on an unconfigured/vestigial TTS endpoint; (3) address CJ-P2-13 (stale `IsReady`) so the indicator can't lie. **Confirm with a live re-test (see D2).**

### A3. Two-step command "open notepad and type something" does not work  →  ROOT CAUSE CONFIRMED
- Replay `session_20270101_154721`: task "open note pad and type hello world" → instant tool_call `open` with target **"note pad and type hello world"** (the entire remainder) → "cannot find the file specified."
- `InstantCommandMatcher.MatchOpen` matches `^open\b` and greedily takes everything after as the target. It hijacks **multi-step** commands that should fall through to the planner.
- Downstream, even if it fell through, the planner would drop the model's `tool_calls` (CJ-P0-1) and fail (CJ-P0-2).
- Fix: instant matchers must bail on sequencing language ("and", "then", "after", multiple verbs) and defer to the planner; planner tool-call parsing must work (CJ-P0-1/P0-2). Also resolve "note pad" → notepad.

### A4. Second command "close notepad" sits at "working" then fails  →  ROOT CAUSE CONFIRMED (live CJ-P0-2)
- Replay `session_20270101_164512`: "close notepad" → turns 1,2,3 (~35–40 s apart) → **provider HTTP 400: "Cannot have 2 or more assistant messages at the end of the list."** → Failed. User saw "working" for ~73 s.
- This is **Antigravity CJ-P0-2 confirmed in the field**: the planner builds a malformed chat history (assistant messages appended without `tool_calls`, no `tool_call_id`, out-of-order user messages), which the real llama.cpp/qwen4 server rejects. The 400 then triggers the `reasoning_effort` retry (CJ-P3-3), doubling the wait.
- "close" is not an instant command, so it goes to the planner → hits the broken history. "open notepad" worked only because it used the instant fast-path.
- Fix = CJ-P0-1 + CJ-P0-2 (+ CJ-P1-4 per-action recovery, CJ-P3-3 retry scoping).

### A5. "Test confirmation" button — purpose unclear  →  EXPLAINED, needs UX fix
- `OnTestConfirmation` (MainWindow.xaml.cs:2444) applies the Auto-proceed checkbox, then fires a **fake** `ConfirmationRequest` ("Send test email?", 20 s countdown) through the real `ConfirmationGate`, and reports the outcome in the status line. **Nothing is sent** — it only exercises the safety pill/confirmation flow.
- Problem: it sits next to Run/Stop on the main screen (looks like a core control) and its purpose isn't obvious. Fix: relabel/move it (e.g., Settings→Safety→"Preview confirmation popup") and/or add a clearer tooltip + one-line explainer.

---

## Part B — Antigravity (Gemini) code review: status

All 4 P0 findings were independently re-verified against current source (they pre-date 0.2.2 and are **not** regressions):
- **CJ-P0-1** tool_calls parsed from `choices[i].tool_calls` instead of `choices[i].message.tool_calls` → real servers' tool calls dropped. CONFIRMED. (Root of A3/A4.)
- **CJ-P0-2** chat history breaks the tool protocol. CONFIRMED LIVE (A4's HTTP 400).
- **CJ-P0-3** Drive-mode click/type hits wherever the cursor/focus is (safety bug). CONFIRMED structurally.
- **CJ-P0-4** UIA runtime ID truncated to 2 ints → element collisions / stale refs. CONFIRMED.
- 14 P1, 17 P2, 12 P3 as listed in the review. Sampling held up; none appear fabricated.

**Key point:** the user's field issues A3/A4 are real-world confirmations of the review's top P0s. Fixing the review's P0 batch fixes the "app isn't functional" core.

---

## Part C — Combined, phased plan

Guiding rules (from the review + standing conventions): priority order; **regression test per P0/P1**; never weaken a safety check; small commits, one per finding ID; verify-before-commit; VM smoke (Notepad/Settings/Explorer) for input/UIA/capture changes.

**Phase 1 — Core loop restored (fixes A3, A4; the review's P0s).** *Highest value; makes the app usable.*
- CJ-P0-1: parse `tool_calls` from `choice.Message`; golden-file tests from real llama.cpp/vLLM responses; fix the test fixtures that copy the wrong shape.
- CJ-P0-2: real protocol — `ChatMessage.ToolCalls`/`ToolCallId`, wire `tool_calls`/`tool_call_id`, append a NEW user message per turn (keep only latest screenshot), return real tool results.
- CJ-P0-4: full `int[]` runtime ID + resolve via property-condition under the target window root.
- NEW (A3): instant matchers bail on multi-step/sequencing input → defer to planner; app-name resolution ("note pad"→notepad).
- CJ-P1-3: instant-command `#0` refs → focused-element target; modifier chords; explicit DoubleClick/RightClick/Again.
- CJ-P1-4: per-action error recovery (return error as tool result, bounded retries) so one failure doesn't kill the session.
- CJ-P3-3: scope the `reasoning_effort` retry to 400s that mention it.

**Phase 2 — Correct + safe input targeting (review P0/P1 safety).**
- CJ-P0-3 (move+focus before click/type, one SendInput batch), CJ-P1-6 (drag start), CJ-P1-7 (background client coords), CJ-P1-5 + CJ-P1-12 (unified snapshot + cached UIA), CJ-P1-14 (gate element check).

**Phase 3 — Safety hardening.**
- CJ-P1-1 (hook-thread → channel → worker + watchdog), CJ-P1-2 (no auto-proceed for OpenDangerous/Credentials/Pay; MCP default deny), CJ-P1-11 (dangerous-open allowlist + normalization), CJ-P2-1 (word-boundary keywords — kills "display"→pay), CJ-P2-7, CJ-P2-11.

**Phase 4 — Voice robustness (fixes A2).**
- "Enable Voice" auto-runs the health check and sets the dot; stop failing the Connection test on an unconfigured TTS endpoint (decide TTS scope, D3); CJ-P2-13 (IsReady/Crashed/Job-Object), CJ-P1-9 (CTS race), CJ-P1-10 (MicCapture clipping/use-after-free), CJ-P2-14 (hash-verify server binaries).

**Phase 5 — Onboarding + UX (fixes A1, A5).**
- First-run/onboarding behavior per D1; add "Show tour" + "Reset app data"; relabel/relocate the Test-confirmation button.

**Phase 6 — Remaining P2/P3 + capture.**
- CJ-P1-8 (capture on-demand / restartable), then the P2/P3 backlog.

**Verification per phase:** `dotnet build` 0 warnings → full suite green → build test MSI → VM smoke (core commands for Phase 1; input/UIA/capture for Phase 2). Publish stays gated until the user says go.

---

## Part D — Decisions (RESOLVED 2027-01-01 via user)

- **D1 (onboarding):** ✅ On uninstall, ask **"Delete settings & data?"** so a reinstall is truly clean. → WiX uninstall dialog + remove `%APPDATA%\CloudJump` + `%LOCALAPPDATA%\CloudJump` when the user opts in. (Also keep a "Show tour" / "Reset app data" option for non-uninstall resets.)
- **D2 (voice diagnosis):** ✅ Orchestrator ran the live re-test. **Result: GREEN.** On the VM just now: `/health` → HTTP 200 `{"status":"ok"}`; transcription probe (1 s silence WAV → `/v1/audio/transcriptions`) → HTTP 200 `{"text":" [BLANK_AUDIO]"}`. The STT Test button's exact probe path succeeds end-to-end, and the dot-wiring code is correct. **Conclusion: the backend is healthy and the button works when clicked — in the user's last session the STT "Test" button was simply never clicked (only "Enable Voice" was, which starts the server but does NOT run the health check).** Fix = make "Enable Voice" also run the health check and light the dot, so the expectation is met.
- **D3 (TTS):** ✅ Investigated. **TTS output is explicitly out of v1 scope** — `docs/DESIGN.md`: "Output | text only (no audio out — TTS must be separate/local)" and "optional local TTS later." TTS was evaluated (`docs/TTS-EVALUATION.md`, WinRT local TTS) but deferred. **Recommendation:** (1) stop defaulting `TtsEndpoint` to the whisper STT server (`http://127.0.0.1:8080/v1`) — leave it empty until a real TTS server exists; (2) the Connection "Test" should treat an empty/unconfigured TTS endpoint as "not configured" (neutral), not "Failed" (red); (3) keep TTS as a documented future option. This removes the false-red without removing anything that works.
- **D4 (scope):** ✅ **Fix everything — all 47 review findings + the 5 user-reported issues** — before any re-test or publish.
- **D5 (cadence):** ✅ **Batch all agreed fixes, then ONE build** for the user to re-test on the VM. (Phasing below is for organizing/verification, not for separate releases.)

## Part E — Live voice re-test evidence (2027-01-01)

```
STEP 1: GET /health            -> HTTP 200  {"status":"ok"}
STEP 2: transcription probe    -> HTTP 200  {"text":" [BLANK_AUDIO]"}
RESULT: STT Test button would show GREEN (dot + 'stt: healthy').
```
Whisper server: running (pid 11288), `--model ggml-small.bin`, all VC++ runtime DLLs present, bound 127.0.0.1:8080. The 0.2.2 voice fix is confirmed working in the field.