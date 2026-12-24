# CloudJump 0.1.1 — Release Notes (DRAFT)

> **Status: DRAFT** — task t_319612ce, drafted 2026-12-24.
> Based on COMMITTED state: `git log v0.1.0..HEAD` at HEAD `da2f257` (77 commits since tag `v0.1.0`).
> Install-guidance section follows the approved template in `docs/RELEASE-PLAN-v1.1.md` §3.
> Not yet published; orchestrator review before any GitHub release use.

---

## Install

**Install this file → `CloudJump-0.1.1-x64.signed.msi`** (x64 Windows) or **`CloudJump-0.1.1-arm64.signed.msi`** (ARM64 Windows). Do not install any other file from this release.

Install this file because it is the code-signed build: the digital signature lets Windows verify the installer came from CloudJump and was not modified in transit, and it is the only build the in-app updater will ever offer you. The in-app updater (Check for updates) downloads this same signed file automatically, so you only need a manual install the first time.

The plain `CloudJump-0.1.1-x64.msi` / `-arm64.msi` files are re-published for enterprise/automation paths that consume raw MSIs; they contain identical bits and the same product identity, but you never need them as a human.

Migration (one-time, only for very old builds): if you installed a CloudJump build from on or before 2026-12-21, uninstall it first from Settings → Apps — older builds had unstable product IDs and can coexist with new ones, leaving a broken mix of files. Machines that ran the 2026-12-22 or later V1 build upgrade in place with no action.

Verify before installing (optional): compare the file's SHA-256 with the `.sha256` file published beside it (`certutil -hashfile <file> SHA256`).

---

## What's new in 0.1.1

### Window behavior: minimize-to-tray + compact layout (T6b / FB-8, `27648cc`)
- Both the **X button and the minimize button now hide CloudJump to the system tray** instead of exiting; the process keeps running and can be restored from the tray at any time.
- **Tray "Exit" is the only real exit** — it runs the same clean shutdown sequence as X-close (see below), with an exactly-once guard.
- The main window's task list was made more compact (350 px → 160 px) so the window takes less screen space.
- Covered by 11 new `TrayLifecycleTests`; full suite verified 1053/1053 at commit time.

### Clean shutdown sequence (T6a / FB-9, `349cfca` + QA fixes in `27648cc`)
- CloudJump now shuts down through a **deterministic, idempotent sequence**: cancel → join/timeout running work → dispose voice/whisper child processes (bounded) → stop capture → dispose composition/overlay → dispose session factory → stop update checks → exit.
- This fixes the FB-9 unclean-exit root cause: X-close and tray Exit are both wired through the same sequence, so background tasks and child processes can no longer be orphaned or crash the exit path.
- Post-implementation QA fixes (T6a, `27648cc`): the shutdown fault-continuation now correctly observes late-faulting background tasks, and a BOM artifact was removed.
- Covered by `ShutdownSequenceTests` (ordering, idempotency, cancellation, join/timeout, fault containment, voice-hang timeout).

### Updater reliability fixes (pre-ship audit F1 + F2, `4a29f97`)
A read-only audit of the app-side updater against the v0.1.1 public feed (`docs/AUDIT-updater-feed-v0.1.1.md`) confirmed the verification chain is solid end-to-end (Ed25519 + SHA-256, fail-closed at every layer) and fixed two defects found on the happy path:
- **F1 (HIGH) — consent dialog thread-affinity:** the "Install & Restart" consent dialog was invoked off the UI thread, which would have thrown before ever showing, breaking the entire in-app install path after a successful download. The dialog is now marshalled onto the UI thread via a dispatcher queue bridge; enqueue failure (app closing) is treated as cancelled.
- **F2 (MEDIUM) — same-version contract:** an up-to-date feed result was returned as a non-null "update", which would make the updater offer v0.1.1 reinstall forever after the first install. `CheckAsync` now honors its null-means-no-update contract; a regression test was added.
- Audit findings F3–F5 (minVersion forced-update signal, dead `UpdateChecker` stub, `.tmp` cleanup on network failure) are **deferred to post-V1.1** per the audit's own recommendation.

### Settings redesign (T1 / FB-3, FB-4, FB-6, `2fc23ad` + tests `bdd23bc`, `0dc5da3`)
- New **Connections** section in Settings with a **DPAPI-backed key store**, per-service connection tests, and proper error surfacing.
- 23 new unit tests for the settings plumbing; Core.Tests migrated to the Connections schema.

### Open-target validation, Tier 2 (T2, `de4f20c`)
- Open-target validation upgraded to Tier 2 per the user decision D-16 (`docs/PROPOSAL-open-target-validation.md`).

### Scroll and open actions (A+B, C, `59d9d7e`, `f77dbda`, `b7a2a9a`)
- Open and scroll actions now route through the `ActionDispatchExecutor` interceptor.
- Native UIA **ScrollPattern** scrolling with scroll-scoped unfreeze.
- QA hardening: Guide fail-closed behavior, launcher seam fix, scroll-amount cap, and recording.

### Coordinate-input foundation (gated, off by default, `9360f24` + `48fbba4` + `083b0e1`)
- A gated `SendInput` coordinate path (coordinate scroll, truncation-safe drag with compensating button-up) is wired into the input layer and dispatch executor, **behind the `CoordinateInputEnabled` kill-switch, which defaults to false**. It is a Drive-mode-only capability and is not part of the default V1.1 user experience.

---

## Packaging & update feed (release infrastructure)

- **Signed-MSI-first update feed (FB-1, `268b44d`):** `tools/updater/sign-update.ps1` now defaults to the signed x64 MSI, fails fast on unsigned input, derives the manifest URL from the actually-hashed filename (closing the silent hash/URL divergence bug), and runs a post-write guard (re-hash → URL assert → Ed25519 self-verify).
- **`.sha256` sidecars:** the v0.1.1 release publishes 8 assets — x64+arm64 plain & signed MSIs, 2× `.sha256` sidecars, and `update-manifest.json`/`.sig` (decision recorded in `docs/RELEASE-PLAN-v1.1.md` §1).
- **Feed gate (`d7d93bc`, `ed3589b`):** new `packaging/feed-smoke.ps1` validates the live feed path (manifest fetch → Ed25519 verify → schema checks → pinned-MSI download → SHA-256 match); its `-SelfTest` tamper detection is hash-agnostic.
- **Smoke-tool hardening:** `packaging/trial-smoke.ps1` bug fixes (`868d7fc`) and an optional fail-closed pre-install `-ExpectedSha256` check (`50cfa10`); arm64 wxs comment accuracy fix (`50cfa10`).
- **Product identity:** x64 MSI ProductCode pinned in source (`fb0860d`); arm64 comment corrected (`50cfa10`).
- **Version bump + runbook (`08b34a4`):** version 0.1.0 → 0.1.1; `docs/RELEASE-RUNBOOK-v1.1.md` staged the full build/sign/publish sequence.

## Design docs & proposals (not shipped behavior)

- **Coordinate-input E2E test design** (`docs/PROPOSAL-coordinate-input-tests.md`, `adc6631`): a test-design proposal for the gated coordinate-input path — **proposal only; no E2E test suite ships in v0.1.1**.
- **Whisper setup proposal** (`docs/PROPOSAL-whisper-setup.md`): design/reference documentation, revised after fact-check; not shipped behavior.
- The window-UX proposal (`docs/PROPOSAL-window-ux.md`) and open-target-validation proposal were design inputs for work that **did** ship (T6b and T2 respectively).

## Known issues / expectations

- **SmartScreen/Defender warnings persist.** v0.1.1 is signed with the test certificate `CN=CloudJump Test Signing`; signature status will not read `Valid` and trust warnings are expected until a real OV/EV certificate is used (`docs/SIGNING.md`, `docs/RELEASE-PLAN-v1.1.md` §4 R7). Signed-first ≠ warning-free.
- **ARM64:** the update manifest is single-file and x64-pinned, so ARM64 installs receive no in-app updater push — manual install, as with V1 (R3).
- **Downgrade:** the updater never offers an older version; installing an older MSI over a newer one is blocked by `MajorUpgrade` — uninstall first (R4).
- Updater audit F3–F5 deferred to a post-V1.1 cleanup pass (see above).