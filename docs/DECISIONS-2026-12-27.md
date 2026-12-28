# CloudJump Decisions — 2026-12-27 (overnight autonomous session, user grant ~23:00 ET)

**User grant (verbatim, 2026-12-27 ~23:00 ET):**
"ok, I am about to go to sleep, for the next 8 hours, go ahead and make any decisions
needed to keep work progressing, just keep a log of any decisions that you make.
When phase c is done build the latest msi and do a complete smoke test with the VM."

Standing protocol carried (2026-12-21/22 precedents): every autonomous decision gets a
numbered D-NN entry (decision, rationale, scope limits); handoff doc stays current at
milestones; cron monitor stays on.

## D-41 (2026-12-27 ~23:00) — session operating mode: autonomous through Phase C + VM smoke
- 8-hour autonomy grant accepted. Decisions logged here; handoff doc updated at every
  milestone; orchestrator cron (990a403d50b8, 15 min) + V1 watch (8d381b0b6971, 25 min)
  both stay on.
- Scope: finish Phase B (verify+commit deliveries), file+run Phase C (CJ-CR-6, CJ-CORE-7,
  CJ-PARITY-1, CJ-PARITY-2), then FULL suite green, then build latest MSI (x64 signed +
  arm64 signed + sidecars + update manifest + GATE-1), then complete VM smoke on
  192.168.5.79 (trial-smoke + e2e-smoke gates).
- Publication is NOT in the grant: after VM smoke passes, STOP and prepare release
  artifacts + notes; wait for user's go-ahead to publish v0.1.3 (or whatever version).
  Rationale: user said "build the latest msi and do a complete smoke test" — not "release".
- Version decision for the post-Phase-C build: 0.2.0 (feature-level fixes from the Gemini
  review: real mic capture, working planner loop, fixed scrolling/clicking/dragging —
  these are functional upgrades, not patch-level). Confirm against user preference if
  they object before publish.

## D-42 (2026-12-27 ~23:00) — CJ-CORE-5 blocked task: investigate and unblock or REDO
- Board shows t_44be01db (CJ-CORE-5 drag schema + DI) as `blocked` (F1). Per skill
  guidance, `blocked` may be a repo-state gate, not a defect — check runs + comments
  first. If blocked on a legitimate gate (e.g. waiting for another task's files),
  wait; if blocked on a fixable issue (missing unfreeze, unclear scope), resolve and
  promote; if the worker crashed/gave_up, file REDO with analysis inline.
- Rationale: keep the roster productive; user directive "no idle agents" is standing.

## D-43 (2026-12-27 ~23:00) — Phase C filing strategy: file as soon as Phase B lands
- Phase C tasks (CJ-CR-6 polish, CJ-CORE-7 resource leaks, CJ-PARITY-1 overlay
  annotations, CJ-PARITY-2 base64 cache) are NOT yet filed. File them the moment Phase B
  deliveries are verified+committed, with file-ownership walls (no overlap with Phase B
  files still in flight).
- F4 (shares Qwen4 box with orchestrator): keep to light tasks only; CJ-PARITY-2 is a
  good fit (single-file cache change). CJ-PARITY-1 (overlay annotations) is heavier —
  assign to F2 or F3 depending on availability.
- Rationale: parallelize Phase C across the roster; user wants max utilization.

## D-44 (2026-12-27 ~23:00) — VM smoke scope: trial-smoke (9 assertions) + e2e-smoke (8 steps)
- "Complete smoke test with the VM" interpreted as BOTH gates:
  1. Trial-smoke (packaging/trial-smoke.ps1): install/uninstall, whisper bundled,
     settings persist, tray, updater check — 9 assertions.
  2. E2E-smoke (packaging/e2e-smoke.ps1 via VM driver): DryRun + Background scenarios,
     8 steps including real Notepad launch.
- Rationale: e2e gate is the D-35 release gate (must be clean before publish); trial-smoke
  catches installer/packaging regressions. Both must pass for "complete" smoke.
- VM credentials: Get-StoredCredential "TERMSRV/192.168.5.79" [REDACTED]; pass directly
  to New-PSSession -Credential (do NOT re-wrap); SkipCACheck/SkipCNCheck for WinRM.

## D-45 (2026-12-27 ~23:00) — decision log format: this doc, one D-NN per decision
- Each entry: timestamp, decision, rationale, scope limits. Handoff doc gets a summary
  line + pointer to this doc at each milestone. User reads both on return.
- Rationale: user directive "keep a log of any decisions"; precedent D-40 format worked.