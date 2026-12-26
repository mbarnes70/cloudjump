# CloudJump v0.1.1 User Trial Feedback — 2026-12-24

Source: user test spin of the published v0.1.1 (user's own machine; VM/boot-log
evidence confirms the v0.1.1 build ran, but the user's session logs are not
accessible from this host — root causes below are code-verified).
Sequencing follows the standing rule: this batch is worked BEFORE any C/D
expansion. Numbering continues the FB series (FB-1..FB-9 closed in V1.1).

---

## FB-10 — Install/setup has no whisper or voice-model selection (P1)
**Report:** nothing about whisper or voice models appears during install/setup.
**Root cause (verified):** whisper-server.exe is NOT bundled in the MSI — zero
`whisper` references in `packaging/*.wxs`. FB-7's proposal was gated clean, but
the *implementation* (bundle + setup-time model choice) was never tasked/shipped.
Voice setup is runtime-download-only (WhisperServerDownloader + catalog).
**Fix:** see FB-16 (voice overhaul absorbs this).

## FB-11 — Model dropdown spins forever before Refresh (P2)
**Report:** clicking the model dropdown before hitting Refresh shows an endless
spinner — no error, no timeout, before AND after entering the API key.
**Root cause (likely):** `Services/ModelsApiClient.cs` call with no timeout and
no "endpoint not configured" state — the UI binds to a task that never completes
or fails silently. (Confirm during fix.)
**Fix:** hard timeout (e.g. 10 s), explicit error state in the dropdown
("Could not reach endpoint — check settings"), manual-entry fallback, and a
"configure an endpoint first" hint when no key/URL is set. Never an endless spinner.

## FB-12 — Layout does not scale; no scrollbars; content off-screen (P1)
**Report:** the screen does not scale to the available resolution and there are
no scrollbars to reach parts outside the display.
**Evidence:** boot.log shows fixed `SetWindowPos(960x600/960x560 @ 96dpi)`;
content is fixed-size stacks inside — on smaller/hi-DPI displays content is
clipped with no way to reach it.
**Fix:** ScrollViewer around the main content column; responsive window sizing
(fit to work area, sane minimums); DPI-aware layout pass; verify at 125%/150%
scaling and 1366x768. Owner-walls: MainWindow.xaml layout regions ONLY (voice
settings content and mode-selector changes are separate tasks — serialize).

## FB-13 — Tray icon is a blank area (P1)
**Report:** minimized to tray shows a blank area instead of an icon.
**Root cause (verified):** no `ApplicationIcon` is set in CloudJump.App.csproj —
the exe has NO icon resource. `TrayIcon.LoadTrayIcon()` does
`ExtractIconEx(path, 0, ...)` → fails (no icon) → fallback
`LoadImage(NULL, "main", ...)` → also NULL → Shell_NotifyIcon gets a null icon
→ blank tray slot. (NIM_ADD succeeds, so it looks "registered" but paints nothing.)
**Fix:** create a proper `CloudJump.ico` (from the existing Assets logo), set
`<ApplicationIcon>` in the csproj, and make LoadTrayIcon load the embedded icon
reliably (fallback chain + null-check with a system-icon last resort). Verify the
icon actually renders (not just NIM_ADD=True).

## FB-14 — Session modes are confusing; terminology unexplained (P1, proposal-first)
**Report:** "The session modes don't make sense. what is dryrun plan what)? What
is guide? what about background and drive? how would you use background?"
**Current semantics (code-verified, for the proposal to plain-language-ize):**
- **DryRun** — plan only: shows what it *would* do, executes nothing (safe rehearsal).
- **Guide** — observe & narrate: read-only; explains steps; never acts (fail-closed).
- **Background** — acts via UIA patterns without moving the real pointer/keyboard.
- **Drive** — real mouse/keyboard input; requires explicit opt-in gate (D-16).
**Fix:** proposal task (docs-only) defining: plain-language names/subtitles,
one-line descriptions in the UI, default-mode recommendation per situation, and
whether any renames are warranted. User sign-off before implementation.

## FB-15 — Session mode belongs in the main menu, not Settings (P1)
**Report:** "Session mode should be in the main menu, not settings."
**Root cause (verified):** ModeCombo lives inside the collapsed
`SettingsExpander` (MainWindow.xaml Row 3) — easy to miss entirely.
**Fix:** promote the mode selector to the always-visible main UI (top bar),
keeping the detailed explanations in settings/proposal copy. Serialize with
FB-12 (same file/regions).

## FB-16 — Voice pipeline broken end-to-end (P0 for voice; decomposed)
**Report bundle:**
1. "Enable voice" says **failed**; "Download voice server" says **failed**
   (model download DID work).
2. Voice server should be part of setup, with the initial voice-model choice.
3. STT Language should default to **English** and be a dropdown of spelled-out
   names ("English", not "en").
4. "Server executable" box is confusing — "Whisper is the executable, it is not
   something that can be changed."
**Root causes (verified/partial):**
- (1) Server download is pinned to whisper.cpp `b5907/whisper-bin-x64.zip` with
  `ServerSizeBytes = 9,168,428` — pinned size/sha must be re-verified against
  the actual asset; a mismatch makes every download "fail" (downloader is
  fail-closed by design). Also possible: the ZIP layout changed (downloader
  strips a `Release/` prefix).
- Enable-voice fails because no server exe exists (not bundled, download fails).
- (3) VoiceConfig stores ISO-639-1 codes ("en"); UI shows raw codes.
- (4) The executable-path box is an advanced escape hatch surfaced as if required.
**Decomposition (serialize on collisions):**
- **16a (P0):** diagnose + fix the server download (verify URL/size/sha/layout;
  fix catalog or downloader). Files: `src/CloudJump.Voice/WhisperServerCatalog.cs`,
  `WhisperServerDownloader.cs` + tests.
- **16b (P1):** bundle whisper-server.exe (+ required DLLs) in the MSI and add a
  setup-time step: voice on/off + initial model choice (large/small) with
  progress. Files: `packaging/*.wxs`, onboarding/setup UI. Depends on 16a.
- **16c (P1):** voice settings UX — language dropdown with spelled-out names
  (default English), hide/lock the server-executable box behind an "Advanced"
  disclosure, clearer enable/download status text. Files: MainWindow.xaml(.cs)
  voice section, `VoiceConfig`. Serialize with FB-12 (MainWindow.xaml).

## FB-17 — "Check for updates" crashes the app (P0 — verified root cause)
**Report:** clicking Check for updates crashed and ended the program.
**Root cause (code-verified):** `OnCheckNowClicked` is `async void` and uses
`ConfigureAwait(false)`; every UI update AFTER the first await
(`StatusLine.Text = ...`) executes on a thread-pool thread → cross-thread
access throws → the `catch` block itself touches `StatusLine.Text` → throws
again → **unhandled exception in async void → process dies**. (My F1 dialog fix
is not implicated — the crash is in the status-line writes; the dialog path is
dispatcher-marshalled.)
**Fix:** remove `ConfigureAwait(false)` from UI-touching awaits in this handler
(or marshal all UI writes via DispatcherQueue) + **audit every other `async void`
UI handler for the same pattern** (OnEnableVoiceClicked, OnDownloadServerClicked,
model-dropdown handlers, etc.) and fix all instances. Add a defensive
`DispatcherUnhandledException`/`TaskScheduler.UnobservedTaskException` logger
so future crashes leave a trace instead of dying silently.

## FB-18 — Core function fails: "open notepad" does nothing (P0 — user's top concern)
**Report:** "the app just doesn't work, it can not even perform a basic function
like have a user type or say open notepad and notepad opens. I see it doing
tasks like this on this machine, so I wonder if there is a problem with the way
the testing process is handing commands to the app during testing?"
**Honest process answer:** YES, there is a testing gap. Our verification covered
install/launch/uninstall (VM smoke) and headless harness tests with fake
components — the real user path (type/speak command → plan → mode/gate →
action executes) was NEVER exercised end-to-end on a real machine by a real
user until now. This task closes that gap.
**Leading hypotheses (code/log-verified starting points):**
1. **Fresh installs default to the FAKE provider** ("defaulting provider to
   'fake' for offline demo" — boot.log) and **DryRun mode** (boot.log:
   "composed (mode=DryRun)"). In that state "open notepad" produces a *plan*
   and executes NOTHING — looks broken to the user.
2. Even with a real provider, DryRun/Guide never execute; Drive requires the
   opt-in gate. Mode semantics are undiscoverable (see FB-14/15).
3. If the user entered an API key but the endpoint URL/model were unset, the
   brain call may fail silently (ties to FB-11).
**Task:** (a) reproduce + diagnose on the VM with the fake provider AND with a
real LAN endpoint if reachable; (b) build a repeatable E2E functional smoke
(`packaging/e2e-smoke.ps1`): type "open notepad" → verify plan → enable the
appropriate mode/gate → verify Notepad actually opens → clean up; (c) findings
doc listing the exact UX/code fixes needed (onboarding defaults, mode
discoverability, error surfacing). F3 does NOT edit src/ — fixes are filed as
follow-up tasks (wall: tests/, packaging/, docs/ only).

## FB-19 — Unclear how to talk to the app (P2)
**Report:** "once speech to text works, it doesn't seem clear how you actually
talk to the app? Is it PTT, a wake word?"
**Current state (code-verified):** typed commands go in the task box; the voice
pipeline is PTT (push-to-talk) in voice settings — transcribed speech fills the
task box. There is NO wake word (not planned for V1.1). Nothing in the main UI
explains this.
**Fix:** docs/INTERACTION-MODEL.md (orchestrator drafts) + surface a visible
"how to give tasks" hint in the main UI (placeholder text + a PTT button once
voice works). Serialize UI changes with FB-12/FB-15.

---

## Priority summary
| ID | Priority | Theme |
|----|----------|-------|
| FB-17 | P0 | crash on update check (root cause verified) |
| FB-18 | P0 | core command path never E2E-tested; likely DryRun+fake-provider defaults |
| FB-16a | P0 | voice server download broken |
| FB-13 | P1 | tray icon blank (no exe icon resource) |
| FB-12 | P1 | layout scaling / no scrollbars |
| FB-16b | P1 | bundle whisper in MSI + setup-time voice/model choice |
| FB-16c | P1 | voice settings UX (language names, hide exe box) |
| FB-14 | P1 | session-mode plain-language proposal (user sign-off) |
| FB-15 | P1 | mode selector to main UI |
| FB-10 | P1 | (absorbed by FB-16b) |
| FB-11 | P2 | model dropdown timeout/error states |
| FB-19 | P2 | interaction-model docs + PTT surfacing |

## Process fixes this batch forces
1. **Real E2E smoke** (FB-18b) becomes a release gate: a command must be typed,
   planned, and executed (app actually opens) before any future publish.
2. **Fresh-install defaults must be honest**: if the default provider/mode cannot
   execute anything, the UI must say so loudly (onboarding task).
3. **async void + ConfigureAwait(false) audit** (FB-17) becomes a standing
   review item for every UI-handler PR.
## User decisions (2026-12-25, D-40) — all three gated items answered
1. **FB-16b/FB-10:** whisper ships IN the MSI by default and is removed on uninstall; the only user choice is the voice model, default = small. => Option A bundling (t_5572fcca) + setup-time model picker (t_3543a700). ARM64 bundling deferred (x64-only pinned asset).
2. **FB-14:** proposed plain-language labels approved as written (t_422d64cf).
3. **FB-18 F5:** endpoint becomes a provider dropdown (OpenAI, Anthropic, Gemini, + custom entry, + local qwen4 marked "(dev)" while in active development) (t_74fa0023).

## FB-18-F5 — LLM endpoint provider dropdown + custom option (P1, USER-APPROVED)

OPEN FOLLOW-UP (user, 2026-12-25): decide when to remove the local qwen4 dev endpoint from the provider dropdown.
