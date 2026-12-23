# V1 Trial Feedback — 2026-12-22 (user trial on secondary machine)

Source: user testing `CloudJump-0.1.0-x64.signed.msi` from the v0.1.0 GitHub release.
Owner: orchestrator (user-directed feedback log). More items will be appended as the
user continues testing. **Sequencing (user directive):** after A+B ships, address this
batch and roll it out BEFORE continuing on C/D. C/D workers keep preparing in
parallel (user-approved earlier same day), but nothing from C/D ships ahead of this batch.

Status key: `LOGGED` = acknowledged, not yet task-filed · `IN-FLIGHT` = already covered
by a running task · `FIXED` = done.

---

## FB-1 — Release structure ambiguous: signed vs unsigned (LOGGED)
User: "should a user download the signed or unsigned version? Is it vague as to if
both versions will be updated?"

**Answer/decision:**
- **Humans install the `.signed.msi`.** The plain `.msi` exists only because the
  updater manifest pins the UNSIGNED bytes (Ed25519 + SHA-256 already guarantee
  integrity, so Authenticode is redundant on the feed path).
- **Both assets are republished with every release**; the feed
  (`releases/latest/download/update-manifest.json`) always points at the newest
  plain MSI, so the in-app updater always gets the current version.

**Fix (V1.1 pipeline):** pin the manifest at the SIGNED MSI hash so only ONE
user-facing artifact exists per platform; drop the plain MSI from the release
(or keep it but rename to make the feed-only role obvious). Update release-notes
template with an explicit "Install this file" line.

## FB-2 — Dry run failed to open Notepad (IN-FLIGHT)
Known V1 gap: the frozen `InputPlanExecutor` throws on `open`
(`InputPlanExecutor.cs:162`). V1.1 task `t_6a0eac47` (freellmapi-1) implements
`open` (apps/files/URLs/mailto) behind the existing safety gate via the
`CloudJump.Actions` decorator. Ships in V1.1. Verify dry-run reporting parity
as part of acceptance.

## FB-3 — qwen4 endpoint stalls on "CloudJump thinking" (LOGGED; root cause CONFIRMED)
**Root cause (orchestrator probe, 2026-12-22):** the user's local qwen4
(192.168.5.70:8096) **requires an API key** — `GET /v1/models` returns
**401 without** a key, **200 with** one. The app supports keys ONLY via an
environment variable name (`OpenAiCompatibleClient.cs:219-233`,
`ApiKeyEnvironmentVariable`); there is no UI to enter a key, so the app cannot
authenticate. Secondary UX defect: on connection failure the UI sits on
"thinking" with no error message or timeout surfaced on the main path.
(Endpoint contention with dev agents is possible but NOT the primary cause.)

**Fix:** covered by FB-4 (API-key field in settings) + FB-6 (connection status
indicator + test button) + a new sub-item: **surface provider errors/timeouts in
the main flow** — never leave "thinking" up after a failed/401/timeout response
(show the error state, allow retry).

## FB-4 — Settings redesign: endpoint / API key / model (LOGGED)
User proposal + orchestrator input:
1. **Endpoint: free text entry for now**; later add a dropdown of common
   providers + "Custom/Local" option. AGREE.
2. **API key field: required** (masked/secret storage — Windows DPAPI or
   Credential Manager, NOT plaintext settings.json; SecretScrubber must keep
   masking it in logs/timelines). This is the FB-3 blocker.
3. **Model: dropdown populated by querying the endpoint** (`GET /v1/models`),
   with manual text fallback if the query fails. AGREE — pairs with FB-6 test
   button.
4. **Provider text box: remove.** OpenAI-compatible is the de-facto standard;
   default the internal provider to `openai-compatible` and hide it. If other
   provider families are ever added, expose them as a dropdown/radio list —
   never free text. AGREE.

## FB-5 — "Pill" jargon in hover text (LOGGED)
"Pill" = the **confirmation pill**: the small floating overlay that appears
before a gated action executes, showing a countdown and auto-proceeding on
timeout (built in P2-6). End users don't know the term. **Fix:** rewrite
user-facing copy — "confirmation popup" / "countdown bar"; keep internal names.

## FB-6 — Connection settings grouping + status lights (LOGGED)
- Decision-LLM and TTS settings **together in one settings section**.
- **Green/red connection indicator** per model endpoint + a "Test connection"
  button (reuses the FB-4 `/v1/models` query). Red light must show WHY
  (401/timeout/unreachable) — ties into FB-3 error surfacing.

## FB-7 — Whisper belongs in install/uninstall (LOGGED; user refined 2026-12-22)
Today whisper-server provisioning is runtime (P6-3/P6-9: download/provision at
first use; catalogs already define small + large-v3-turbo models with SHA-256).
User requirements (refined):
- **Bundle `whisper-server.exe` in the MSI.** LICENSING ANSWERED: whisper.cpp
  and ggml are **MIT** (verified 2026-12-22) — bundling is legally clean; just
  ship the MIT license text in the install (MSI LicenseFile / bundled LICENSE).
  Models are MIT too (OpenAI Whisper weights) — no redistribution barrier.
- **End of setup: user chooses which model(s) to download** (large vs small).
- **Model management for flexibility:** download on demand, **switch between
  large and small models**, and **delete unneeded models** (disk is the user's
  call). Existing catalog + downloader is most of the machinery — needs UI +
  wiring into settings.
- **Probe for an existing whisper install** (ask for ip/port if present, per
  user) else use the bundled server.
- **Uninstall removes** provisioned whisper artifacts (server + model choice:
  ask user or keep models; decide at task time).

## FB-8 — Window too large, empty space, minimize behavior (LOGGED)
- Shrink the window; compact, logical layout (less empty space).
- Minimize to the **system tray (toolbar), not the taskbar** — app is a
  companion to computer use, should stay out of the way. Tray infrastructure
  exists (P0-1); wire minimize-to-tray + restore.

## FB-9 — App does not exit cleanly; blocks uninstall (LOGGED; preliminary root cause)
User: clicking the window "X" made the app go away, but Windows uninstall said
the app was still running and had to be killed (without reboot). Needs a clean
exit.

**Preliminary root cause (orchestrator code read, 2026-12-22):**
- `MainWindow.OnWindowClosed` (MainWindow.xaml.cs:1513) disposes components
  but NEVER terminates the process — no `Application.Current.Shutdown()`, and
  fire-and-forget `_voice.DisposeAsync()` (line 1535) races process exit.
- The app spawns `whisper-server.exe` as a child process
  (WhisperServerManager/DefaultProcessLauncher); nothing on the close path
  kills/awaits the child, so it can linger after the window closes.
- Background loops (VoiceSession, frame capture, MCP session, update timer)
  have no join/cancel guarantee on close.
NOTE: interacts with FB-8 — if X is rewired to minimize-to-tray, the REAL exit
path (tray Exit menu) must still do a clean shutdown. Fix must cover both.

**Fix scope (task at rollout time):** explicit shutdown sequence on real exit —
cancel+join background loops with timeouts, kill/await whisper child, dispose
composition/overlay, then `Application.Exit`/process exit; uninstaller path
verified (install → run → X → uninstall WITHOUT Windows forced-kill prompt).

---

## Rollout plan (draft, pending user confirm as more feedback arrives)
V1.1 = A+B (FB-2) + this batch: FB-1 (release cleanup), FB-3/4/6 (settings +
keys + status + error surfacing), FB-5 (copy), FB-7 (whisper packaging + model
management), FB-8 (window UX), FB-9 (clean exit). Then C/D resume ship order.
File as worker tasks with file-ownership walls when the user confirms the final
list.