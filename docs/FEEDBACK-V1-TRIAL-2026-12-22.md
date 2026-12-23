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

## FB-7 — Whisper belongs in install/uninstall (LOGGED)
Today whisper-server provisioning is runtime (P6-3/P6-9: download/provision at
first use). User wants it part of setup:
- **Bundle `whisper-server.exe` in the MSI** (small binary; the MODEL file is
  the big one — decide: bundle model in MSI vs first-run download with visible
  progress; orchestrator to check sizes before filing).
- **Probe for an existing whisper install** (ask for ip/port if present, per
  user) else install/bundle.
- **Uninstall removes** provisioned whisper artifacts.

## FB-8 — Window too large, empty space, minimize behavior (LOGGED)
- Shrink the window; compact, logical layout (less empty space).
- Minimize to the **system tray (toolbar), not the taskbar** — app is a
  companion to computer use, should stay out of the way. Tray infrastructure
  exists (P0-1); wire minimize-to-tray + restore.

---

## Rollout plan (draft, pending user confirm as more feedback arrives)
V1.1 = A+B (FB-2) + this batch: FB-1 (release cleanup), FB-3/4/6 (settings +
keys + status + error surfacing), FB-5 (copy), FB-7 (whisper packaging),
FB-8 (window UX). Then C/D resume ship order. File as worker tasks with
file-ownership walls when the user confirms the final list.