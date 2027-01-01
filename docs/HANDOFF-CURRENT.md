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

**Last updated: 2027-01-01 05:35 ET**

| Field | Value |
|---|---|
| Project | CloudJump — voice-driven desktop automation (WinUI 3 app + planner + safety gate) |
| Repo | `C:/Users/mbarn/cloudjump`, branch `main`, remote `github.com/mbarnes70/cloudjump` (PUBLIC) |
| HEAD | `1c5c0af` (docs: handoff) — local == origin |
| Current version | **0.2.1** (csproj = single source of truth; ProductCode is version-derived) |
| Orchestrator | Hermes profile `local-model---boss` (this session's rules live in its MEMORY/skills) |
| Worker roster | freellmapi-1/2/3 (full tasks), freellmapi-4 (light only, shares Qwen4 inference box), freellmapi-5 RETIRED. Kanban board: `hermes kanban --board cloudjump` |
| Live published release | **v0.1.0** (v0.1.1 also published 2026-12-24; see doc map). v0.2.1 is built+signed+VM-tested but **NOT published** |

## 2. Current state (snapshot)

- **All four user-test-fix tasks (UT-A…UT-D) DONE, verified, committed, pushed.** The user's
  6-issue manual test of 0.2.0 (2026-12-31) is fully addressed in source:
  - UT-D run crash (`42b888e`), UT-C voice/STT (`6ef94a7`), UT-B qwen4 preset prefill
    (`3b44feb` + `3426b86`), UT-A window fit (`14f5ad4`, completed by orchestrator — worker
    stalled), version bump `c9616c0`.
- **Full regression gate GREEN at `c9616c0`**: 13/13 projects, **1,400/1,400 tests, 0 failed,
  0 skipped** (clean worktree `C:/Users/mbarn/cj-gate-ut`; log in hermes scratch `gate-ut-a.log`).
- **v0.2.1 x64 MSI built, signed, staged on the VM** — hashes/registry in section 4.
- **VM smokes PASS:** upgrade-smoke 0.1.0→0.2.1 (0 failures), trial-smoke 9/9, feed gate PASS.
- **VM 192.168.5.79 has 0.2.1 installed for user `Mike`, ready for manual retest.**

## 3. Pending / open items (check off as they close)

- [ ] **USER MANUAL RETEST of 0.2.1 on the VM** — the gating item. User retests the six
  original issues: window fit/scrollbars (Settings expanded, maximized), qwen4 dev preset
  connects with prefilled key, voice enables w/o popup, STT Test green, typed "open notepad"
  runs, onboarding. After testing, orchestrator pulls `%LOCALAPPDATA%\CloudJump` logs via
  WinRM and triages.
- [ ] **Antigravity code review of the UT batch** — report pending as of 2027-01-01 05:35.
  When it lands: triage findings, file fix tasks if real, record verdict in section 6.
- [ ] **PUBLISH v0.2.1 — HELD (decision D-41): needs explicit user go-ahead.** Publish
  sequence when released: rebuild+sign **arm64** MSI too (not done this round — VM is x64,
  manifest is x64-only), `gh release create v0.2.1` draft → upload 8+ assets (x64/arm64
  plain+signed, .sha256 sidecars, manifest/.sig; large-MSI uploads need retry/300s timeout) →
  publish → post-publish full-chain `feed-smoke.ps1` against the LIVE feed → verify unauth.
- [ ] **UT-A visual confirmation** — layout fit verified by computation + unit tests only;
  the user's VM retest is the eyeball check. If the retest still shows scrollbars/overflow,
  file a fix task against MainWindow.xaml (3-column layout) + App.xaml.cs WindowSizing.
- [ ] **STT green-run never confirmed live** — UT-C fixed diagnostics + reachability; no
  successful end-to-end whisper run observed yet. Watch for it in the retest logs.
- [ ] Housekeeping (low priority): gate worktree `C:/Users/mbarn/cj-gate-ut` + scratch
  `stage-vm.ps1`/logs may be cleaned up once v0.2.1 is published.

## 4. Artifacts & key facts (verify against disk/board before trusting; re-hash if stale)

| Artifact | SHA-256 |
|---|---|
| `packaging/out/CloudJump-0.2.1-x64.msi` (unsigned) | `86bdcc36915f7b22e5173fe396b994f29853ee5bdb56512ed6cb776919ff958f` |
| `packaging/out/CloudJump-0.2.1-x64.signed.msi` | `03e872c5af93d02fb184d47b26336b0538ab5c24dd8f86847f76e721522febe7` |
| `packaging/out/vm-staging/CloudJump-0.1.0-x64.signed.msi` (PUBLISHED baseline for upgrade tests) | `7c907c367a1c995d88968a7435f23758b56addef976da9930b1b48b7d65b133c` |

- 0.2.1 x64 ProductCode **`{69827089-E24F-FB38-1702-42B2C03CB76D}`**; UpgradeCode stable;
  0.1.0 PC `{C830BB12-...}`. Manifest `packaging/out/updates/update-manifest.json` pins the
  SIGNED 0.2.1 MSI, url = GitHub v0.2.1 asset path, minVersion 0.1.0; Ed25519 key in
  `packaging/updater-key/` (private key git-ignored).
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
| `docs/DECISIONS-OVERNIGHT-2026-12-23.md` | Decision log D-01…D-41 (D-41 = publish gate). |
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