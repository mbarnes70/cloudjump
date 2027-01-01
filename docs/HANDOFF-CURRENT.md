# CloudJump — CURRENT HANDOFF (living snapshot)

> **Purpose:** resume-from-zero document for chat-session transitions. The Hermes chat
> window has a corruption bug; if a session dies, the NEXT session reads THIS FILE FIRST
> and picks up where things left off. It is a SNAPSHOT, not a log: the state sections are
> rewritten in place, never appended to. Full history lives in
> `docs/HANDOFF-2026-12-22.md` (items 1–86) — read that only when this doc points at it.
>
> **Format rules (for whoever maintains this — human or agent):**
> 1. Every update is stamped `**Last updated: YYYY-MM-DD HH:MM ET**` at the top.
> 2. Sections 2–5 are the LIVE state. Rewrite them completely on each update; never
>    append stale entries. Section 6 (recently closed) is the only append-style section.
> 3. Update this doc at EVERY milestone: task completion, commit, publish, VM change,
>    new user directive, new blocker. If the plug were pulled mid-work, this doc must be
>    enough to finish the work.
> 4. Trim per section 8 when the file grows past ~350 lines.
> 5. Credentials/keys: point at their source, NEVER paste values here (this file is
>    committed to a PUBLIC repo).

---

## 1. Header

**Last updated: 2027-01-01 02:45 ET**

| Field | Value |
|---|---|
| Project | CloudJump — voice-driven desktop automation (WinUI 3 app + planner + safety gate) |
| Repo | `C:/Users/mbarn/cloudjump`, branch `main`, remote `github.com/mbarnes70/cloudjump` (PUBLIC) |
| HEAD | `7cba596` (merge UT-E follow-up t_3b4831c1) — local == origin after push |
| Current version | **0.2.2** (csproj = single source of truth; ProductCode is version-derived). 0.2.1 superseded. |
| Orchestrator | Hermes profile `local-model---boss` (this session's rules live in its MEMORY/skills) |
| Worker roster | freellmapi-1/2/3 (full tasks), freellmapi-4 (light only, shares Qwen4 inference box), freellmapi-5 RETIRED. Kanban board: `hermes kanban --board cloudjump` |
| Live published release | **v0.1.0** (v0.1.1 also published 2026-12-24; see doc map). 0.2.2 is built+signed, VM staging in progress — **NOT published** |

## 2. Current state (snapshot)

- **2027-01-01 overnight: user retested voice on the VM — STILL BROKEN. Root cause
  CONFIRMED and FIXED.** The bundled whisper binaries are MSVC-built and import
  MSVCP140/VCRUNTIME140/VCRUNTIME140_1 (+VCOMP140 via ggml-base); the pinned whisper
  ZIP does not carry them and the VM has no VC++ 2015-2022 redistributable → server
  died at load with 0xC0000135 STATUS_DLL_NOT_FOUND (exit -1073741515). UT-C's
  exit-code diagnostics made it identifiable. Model download had succeeded (487 MB
  ggml-small.bin on VM) — failure was 100% server start. Full record: decision **D-42**.
- **VM hotfix applied + VERIFIED (orchestrator):** runtime DLLs staged app-local in the
  install-dir whisper folder; `--help` exit 0; full server start with the small model +
  `/health` 200; test server stopped. **Voice/STT works on the VM right now.**
- **Permanent fix committed:** `packaging/build-installer.ps1` stages the four imported
  runtime DLLs app-local (fail-closed if the build host lacks them); version bumped to
  **0.2.2**; MSI rebuilt (runtime DLLs verified in the File table), signed, manifest
  regenerated + openssl-verified, feed gate PASS. Trial-smoke + VM re-stage in progress.
- **Worker task `t_3b4831c1` (freellmapi-2) DONE + reviewed + merged (`7cba596`):**
  DecodeExitCode maps 0xC0000135 → VC++ runtime hint in LastStartFailure; downloader
  seeds the 4 runtime DLLs into the download path (orchestrator review fix: default
  bundleDirectory = AppContext.BaseDirectory\whisper so existing callers get it).
  Voice tests 154/154.
- **0.2.2 MSI rebuilt at `7cba596`** (includes the Voice changes), signed
  (`c06ed4f1…`), manifest regenerated + openssl-verified, feed gate PASS. Final full
  gate + trial-smoke running at time of writing.
- Prior UT-A…UT-D fixes remain committed (`42b888e`, `6ef94a7`, `3b44feb`+`3426b86`,
  `14f5ad4`, `c9616c0`); gate was GREEN 1,400/1,400 at `c9616c0` (0.2.2 differs only by
  packaging + version — a fresh full gate is queued before publish).

## 3. Pending / open items (check off as they close)

- [x] **0.2.2 VM staging DONE + verified (2027-01-01 ~02:40):** trial-smoke steps 1–8 PASS
  (install → launch → full boot → stop → uninstall; step 9 fails only on a pre-existing
  EMPTY dir locked by an unknown handle — environmental artifact, not MSI residue; the MSI
  uninstall removes everything it owns, proven by the dir being empty). Staged via
  stage-vm.ps1; post-stage verify: registry 0.2.2, all 4 runtime DLLs in the whisper dir,
  `whisper-server --help` exit 0, app RUNNING in interactive session 1 (tray + boot.log
  "OnLaunched: complete"). **The app is left running on the VM for the user's morning test.**
- [ ] **USER MANUAL RETEST on the VM** — the gating item: voice enables w/o popup, STT
  Test green, plus the original UT items (window fit, qwen4 preset, typed command).
  After testing, orchestrator pulls `%LOCALAPPDATA%\CloudJump` logs via WinRM and triages.
- [x] **t_3b4831c1** (freellmapi-2) — done, reviewed (1 wiring fix added), merged `7cba596`.
- [ ] **Final full-solution gate at `7cba596`** — running (clean worktree `C:/Users/mbarn/cj-gate-ut`,
  log `$TMPDIR/gate-022-final.log`). Interim gate at `afb9921` was green (13/13 projects).
- [ ] **Antigravity code review** — report still pending. When it lands: triage findings,
  file fix tasks if real, record verdict in section 6.
- [ ] **PUBLISH 0.2.2 — HELD (decision D-41): needs explicit user go-ahead.** Before
  publish: fresh full gate at the publish commit (in flight), rebuild+sign **arm64** MSI
  (deferred — VM is x64), `gh release create v0.2.2` draft → upload assets → publish →
  live-feed `feed-smoke.ps1` full-chain verify.
- [ ] Housekeeping (low priority): gate worktree + scratch scripts cleanup after publish;
  the locked empty `...\Programs\CloudJump` dir on the VM may clear at reboot (harmless).

## 4. Artifacts & key facts (verify against disk/board before trusting; re-hash if stale)

| Artifact | SHA-256 |
|---|---|
| `packaging/out/CloudJump-0.2.2-x64.msi` (unsigned, built @ `7cba596`) | `323446534f28c288ae91d0f5ad60848b4c2e6d1eb87fb12a346af19dd3bd1ee6` |
| `packaging/out/CloudJump-0.2.2-x64.signed.msi` (final, @ `7cba596`) | `c06ed4f1133bd5f183a81dd37a73417ee313186f8b12c835771b86b4ff9e4d16` |
| `packaging/out/vm-staging/CloudJump-0.1.0-x64.signed.msi` (PUBLISHED baseline for upgrade tests) | `7c907c367a1c995d88968a7435f23758b56addef976da9930b1b48b7d65b133c` |

- 0.2.2 x64 ProductCode freshly generated (version-derived); UpgradeCode stable;
  0.1.0 PC `{C830BB12-...}`. Manifest `packaging/out/updates/update-manifest.json` pins the
  SIGNED 0.2.2 MSI (`c06ed4f1…`), url = GitHub v0.2.2 asset path, minVersion 0.1.0; Ed25519
  key in `packaging/updater-key/` (private key git-ignored). NOTE: an earlier 0.2.2 build
  @ `afb9921` (signed `80bc045a…`) was superseded by the `7cba596` rebuild (includes the
  UT-E follow-up Voice changes); its hashes are void.
- Signing cert: self-signed `CN=CloudJump Test Signing`, thumbprint `3C272BB1EA2212035322959190E7B98948990675`,
  valid to 2027-12-21 (CurrentUser\My). "UnknownError" trust status is EXPECTED.
- VM: 192.168.5.79 (ICMP blocked; WinRM 5985 up). Creds: Windows Credential Manager target
  `TERMSRV/192.168.5.79` (user mike) — never print. Install dir
  `C:\Users\Mike\AppData\Local\Programs\CloudJump`; logs `%LOCALAPPDATA%\CloudJump`.
  WinUI 3 crashes in session 0 → interactive launch via scheduled task (LogonType Interactive).
- qwen4 dev endpoint `http://192.168.5.70:8096/v1`, model `Qwen4-35B-A3B-UD-Q4_K_XL`. API key:
  LAN-only, user-approved prefill, rotated post-project. Key VALUE source: boss profile `.env`
  var `HERMES_PROVIDER_QWEN4_35B_F80F1A33_API_KEY` — never paste it anywhere committed.
- Tool paths: gh `C:\Users\mbarn\bin\gh.exe`; openssl
  `C:\Users\mbarn\AppData\Local\hermes\tools\git-2.56.1+1-win32-x64\usr\bin\openssl.EXE`;
  no `pwsh` — use `powershell -NoProfile -ExecutionPolicy Bypass -File <script>`; write .ps1
  files instead of inline PowerShell through bash. Full-solution gate needs ≥1500 s timeout.

## 5. Standing rules (never violate)

- **D-41: publish is user-gated.** No `gh release`, no feed changes, without explicit go-ahead.
- **Verify before commit:** worker "done" is never evidence — review diff, re-run tests,
  reproduce gates. Nobody audits code they recently wrote.
- Safety-critical code (safety gate, input injection, kill switch), VM/live-run, signing and
  publish ops are **orchestrator-only**. Frozen projects (CloudJump.Uia/Input/Brain/Safety)
  need explicit unfreeze decisions.
- ANTI-REVERT: workers never `checkout/restore/clean/stash/reset`; fix code, never revert.
- Secrets (API keys, VM creds) never in board comments, notes, docs, or commits.
- `sign-installer.ps1`: ALWAYS pass `-MsiPath` explicitly. `feed-smoke.ps1`: NEVER run with
  default args pre-publish (use `-FeedBase file:///...` + `-SelfTest`).
- Keep the roster busy (user directive: idle agents get diverted, never idle), but no
  make-work; split parallel tasks by file-ownership walls.

## 6. Recently closed (newest first — trim per section 8)

- **2027-01-01 (overnight):** VM voice/STT failure root-caused (missing VC++ runtime →
  0xC0000135) and fixed at three layers: VM hotfix (verified: server starts, /health 200),
  build-installer runtime staging, 0.2.2 rebuild/sign/manifest. Decision D-42; worker task
  `t_3b4831c1` for the download-path gap.
- **2027-01-01:** UT-A/UT-B/UT-C/UT-D batch closed — all 6 user-test issues fixed in source,
  v0.2.1 built/signed/gate-green/VM-staged. Gate 1,400/1,400 @ `c9616c0`. (Handoff item 86
  in the historical doc has the full detail.)
- **2026-12-31:** v0.2.0 built/signed/staged; user manual test found 6 issues (see item 85);
  UT fix batch filed.
- **2026-12-25:** coordinate-input Phase 3 E2E harness (`t_fc047ae5`) landed; FB-16a/16b/17/18
  feedback items closed.

## 7. Document map (authoritative references)

| Doc | What it holds |
|---|---|
| `docs/HANDOFF-2026-12-22.md` | HISTORICAL log, items 1–86 — full timeline, every decision's context. Append-only; do not trim (it's git history). Item 86 = current milestone detail. |
| `docs/DECISIONS-OVERNIGHT-2026-12-23.md` + `docs/DECISIONS-2026-12-27.md` | Decision log D-01…D-42 (D-41 = publish gate; D-42 = whisper VC++ runtime root cause + fix). |
| `docs/RELEASE-PLAN-v1.1.md` + `docs/RELEASE-RUNBOOK-v1.1.md` | Ship procedure (still the template for 0.2.1+). |
| `docs/PROPOSAL-whisper-bundling.md`, `docs/PROPOSAL-whisper-setup.md` | Whisper bundling (Option B recommended, user decision pending) + setup design. |
| `docs/PROPOSAL-coordinate-input.md`, `docs/PROPOSAL-session-mode-language.md`, `docs/PROPOSAL-window-ux.md` | Design proposals (FB-14 labels need user sign-off). |
| `docs/FEEDBACK-V1-TRIAL-2026-12-22.md`, `docs/FEEDBACK-V1.1-TRIAL-2026-12-24.md` | User trial feedback batches. |
| `docs/QA-REPORT-T5-T1-T3-2026-12-23.md`, `docs/AUDIT-updater-feed-v0.1.1.md`, `docs/SIGNING.md` | QA/audit/signing references. |
| `docs/INTERACTION-MODEL.md` | Orchestrator-drafted; workers don't edit. |

## 8. Trim procedure (keep this file ≤ ~350 lines)

Run whenever this file exceeds ~350 lines, or when closing ≥3 items:

1. **Snapshot sections (2–4):** rewrite in place — delete anything superseded by newer state
   (e.g., old version hashes, closed checkboxes older than the current release). The snapshot
   should describe ONLY the present.
2. **Section 3 (pending):** drop items that closed; move them to section 6 as a one-line entry
   with date + outcome + commit. Never leave a closed item sitting in "pending".
3. **Section 6 (recently closed):** keep the newest **10 entries**; delete the rest. Anything
   older than ~30 days or fully superseded is already in the historical doc or git history.
4. **Section 4 (artifacts):** keep only hashes for the CURRENT version + the last published
   version + any baseline needed for upgrade tests. Purge stale-version hashes.
5. **Never trim:** section 1 header, section 5 standing rules, section 7 doc map, the format
   rules at the top. Those are the contract for the next session.
6. Commit every trim separately: `docs: trim handoff snapshot` — so a bad trim is one
   `git revert` away.
7. If a trimmed detail turns out to matter later, recover it from
   `docs/HANDOFF-2026-12-22.md` or `git log` — never reconstruct from memory.