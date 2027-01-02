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

**Last updated: 2027-01-02 03:45 ET**

| Field | Value |
|---|---|
| Project | CloudJump — voice-driven desktop automation (WinUI 3 app + planner + safety gate) |
| Repo | `C:/Users/mbarn/cloudjump`, branch `main`, remote `github.com/mbarnes70/cloudjump` (PUBLIC) |
| HEAD | `0f87bca` + this doc commit — pushed to origin (origin == main) |
| Current version | **0.2.3** (csproj = single source of truth; ProductCode is version-derived). 0.2.2 superseded. |
| Orchestrator | Hermes profile `local-model---boss` (this session's rules live in its MEMORY/skills) |
| Worker roster | freellmapi-1/2/3 (full tasks), freellmapi-4 (light only, shares Qwen4 inference box), freellmapi-5 RETIRED. Kanban board: `hermes kanban --board cloudjump` |
| Live published release | **v0.1.0** (v0.1.1 also published 2026-12-24; see doc map). 0.2.3 is built+signed+VM-installed — **NOT published** (D-41) |

## 2. Current state (snapshot)

- **REMEDIATION BATCH COMPLETE (2027-01-02 03:30 ET).** Every Antigravity review item
  (CJ-P0/P1/P2/P3) is fixed, verified, and committed. Full history of the batch: git log
  from `3cca159` through `3c19c8c`; the wave-by-wave detail was in this section until now
  (recover via `git log --oneline` — every commit message cites its task id).
- **Final wave (wave 6/7):** t_50972f37 CJ-P2-2R scroll decomposition `b7aae42`
  (Input 156/156); t_d42cb618 CJ-P2-13R Voice Job-Object/Detach-PID/silent-Crashed
  `3a793b2` (Voice 185/185); t_ebc7e90f CJ-P1-3F chord symbol keys `3ff0a9f`
  (Brain 311/311). Board: ALL tasks terminal. Tree clean.
- **FULL-SOLUTION GATE GREEN at `3ff0a9f`+`3c19c8c`** (version-only delta between them;
  no test references the version string): solution build 0W/0E; 13 test projects,
  **1,754 tests, 0 failed** — Actions 71, App 271, Brain 311, Capture 112, Core 106,
  Input 156, InstantCmds 164, Mcp.Server 62, Mcp 23, Protocol 74, Safety 167, Uia 52,
  Voice 185.
- **TEST MSI 0.2.3 BUILT + SIGNED + VM-TESTED (see section 4 for hashes).** Version bumped
  0.2.2→0.2.3 (`3c19c8c`) because 0.2.2 was installed on the VM (skill: fix round over an
  installed version needs a bump). FIRST signing round was QUARANTINED (unsigned hash moved
  between checks — `packaging/out/quarantine-0.2.3-moving/`, do not use); clean rebuild
  hash-stable across re-checks, then signed. Identity verified by readback on the SIGNED
  artifact: ProductCode `{D2C57D02-5ED7-190A-70BB-DA663D382A0C}` (independently re-derived
  from the version string, byte-exact), UpgradeCode stable `{70C47237-...}`, Version 0.2.3.
- **VM 192.168.5.79 clean-install test: PASS (2027-01-02 03:30 ET).** Sequence: killed
  stale 0.2.2 test instance + orphaned whisper-server → uninstalled 0.2.2 (exit 0, no
  registry entries, install dir empty) → wiped per-user app data dirs (clean first-run
  state) → staged signed MSI with fail-closed SHA-256 check → silent install exit 0 →
  exe + bundled whisper-server.exe + VC++ runtime DLLs (app-local under `whisper\`, NOT
  app root — a harness check initially looked in the wrong place; product was correct) +
  registry 0.2.3 under the new ProductCode → launched via interactive scheduled task →
  boot.log `OnLaunched: complete`, no UNHANDLED. **App left RUNNING on the VM (PID 2824,
  session 1) for the user's manual test.** Staging dir cleaned.
- **Publish is NOT done and stays user-gated (D-41).** The update manifest still pins the
  0.2.2 MSI — regenerating it for 0.2.3 is a publish-time step.

## 3. Pending / open items (check off as they close)

- [x] **ENDGAME (2027-01-02 03:30 ET): DONE.** t_ebc7e90f committed `3ff0a9f`
  (Brain 311/311) → full-solution gate GREEN (1,754/1,754, 0W/0E) → version bump
  `3c19c8c` → test MSI 0.2.3 built, hash-stable, signed → VM 192.168.5.79 clean-install
  test PASS (details in section 2). NOT published (D-41 needs explicit user go-ahead).
- [ ] **Awaiting user:** manual test of 0.2.3 on the VM (app left running there) and a
  publish go/no-go decision (D-41). On go: regenerate the update manifest for the signed
  0.2.3 MSI, then follow docs/RELEASE-RUNBOOK-v1.1.md.
- [ ] Housekeeping (low priority): delete `packaging/out/quarantine-0.2.3-moving/` once
  nobody needs the moving-target round for forensics. ~~Push local commits to origin~~
  DONE 2027-01-02 03:50 ET (`4f3c764..0f87bca` pushed; origin == main).

## 4. Artifacts & key facts (verify against disk/board before trusting; re-hash if stale)

| Artifact | SHA-256 |
|---|---|
| `packaging/out/CloudJump-0.2.3-x64.msi` (unsigned, built @ `3c19c8c`) | `670cd38fd82398035874c10d9009b4d3b4326e15068527a835902d6c28a73528` |
| `packaging/out/CloudJump-0.2.3-x64.signed.msi` (final, @ `3c19c8c`; INSTALLED ON VM) | `7dad3357bfc4ed210ff002a4facae19f793c7933b65e01f9e9ef4cdaf6735776` |
| `packaging/out/vm-staging/CloudJump-0.1.0-x64.signed.msi` (PUBLISHED baseline for upgrade tests) | `7c907c367a1c995d88968a7435f23758b56addef976da9930b1b48b7d65b133c` |

- 0.2.3 x64 ProductCode `{D2C57D02-5ED7-190A-70BB-DA663D382A0C}` (version-derived,
  independently re-derived byte-exact); UpgradeCode stable `{70C47237-...}`; 0.2.2 PC was
  `{5E3F4640-...}` (now uninstalled from VM); 0.1.0 PC `{C830BB12-...}`.
  Manifest `packaging/out/updates/update-manifest.json` STILL PINS 0.2.2 (`c06ed4f1…`) —
  regenerate at publish time. Ed25519 key in `packaging/updater-key/` (private key
  git-ignored). The quarantined FIRST 0.2.3 round (unsigned hash moved between checks:
  `4ca420c0…`→`e0038ea1…`; its signed artifact was `DAA71679…`) is VOID — do not use.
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

- **2027-01-02 (03:30):** ENDGAME — remediation batch COMPLETE. t_ebc7e90f committed
  `3ff0a9f` (Brain 311/311); full-solution gate GREEN 1,754/1,754 (0W/0E); version bump
  `3c19c8c`; test MSI 0.2.3 built (first round quarantined for a moving unsigned hash),
  signed, identity readback-verified; VM 192.168.5.79 clean-install test PASS (0.2.2
  uninstalled cleanly, data wiped, 0.2.3 installed + booted, app left running for the
  user). NOT published (D-41).
- **2027-01-02 (02:10):** Wave 5 — five deliveries verified + committed: `7ca891b`
  (EgressGuard), `14aa2b2` (Brain chord/click/Again wiring), `fb01d52` (UiaExporter
  shared adapter), `a2fbe70` (WIX1163 managed CA), `32c5eaa` (Capture codec cache).
  New follow-up filed: t_ebc7e90f (chord symbol keys). VM WinRM probed reachable.
- **2027-01-02 (00:10):** t_f015129f committed `7c74616` (Voice 178/178, Actions
  71/71) and t_872e7cac committed `4f3c764` (Input 132/132) — verified in isolated
  worktree at HEAD+diff (sibling Uia WIP blocked in-tree builds); full Antigravity
  P2/P3 audit done — 3 residuals filed (t_d42cb618, t_50972f37, t_bd78085c).
- **2027-01-01 (23:20):** t_d351cde0 MCP hardening committed `72c65b6` (62/62,
  orchestrator-verified after compile gate cleared); WIX1163 filed as t_9270fc7f;
  all known backlog now filed — 4 workers running, 2 queued for freellmapi-2.
- **2027-01-01 (night):** t_60b4aa68 capture batch committed `396cdc8` (112/112);
  t_b32d8ca5 updater TOCTOU committed `b93a8fe` (267/267); t_9a3dc4cd input batch
  committed `8351b36` (115/115); wave-3 filed (t_872e7cac, t_54fff5ae, t_f015129f,
  t_6872ea95); CJ-P3-10 audited — GetIUnknown leak gone, per-call CUIAutomation
  remainder filed.
- **2027-01-01 (evening):** t_0c7876c5 committed `09d34a2` (Capture 79/79, Voice
  175/175); t_e12267aa committed `abda3e0` (Voice 175/175); capture P2 batch
  t_60b4aa68 + input P2 batch t_9a3dc4cd filed.
- **2027-01-01 (evening):** t_1619d569 Brain hardening committed `07b0f92` (Brain
  291/291, Safety 167/167); MCP hardening t_d351cde0 filed (freellmapi-2); backlog
  audited — CJ-P1-4 + CJ-P3-3 found already fixed in `3cca159`, CJ-P1-3 partial.
- **2027-01-01 (evening):** remediation core wave committed (`3cca159`, `b4d3bec`,
  `79483d7`, `c9e8ac5`); Safety hardening `b71caf2` (t_c2ae6761, 165/165); wave-2 filed
  (t_3aa15ceb, t_d7ddaa4b, t_c2ae6761, t_0c7876c5); Brain batch t_1619d569 filed.
- **2027-01-01 (overnight):** VM voice/STT failure root-caused (missing VC++ runtime →
  0xC0000135) and fixed at three layers: VM hotfix (verified: server starts, /health 200),
  build-installer runtime staging, 0.2.2 rebuild/sign/manifest. Decision D-42; worker task
  `t_3b4831c1` for the download-path gap.
- **2027-01-01:** UT-A/UT-B/UT-C/UT-D batch closed — all 6 user-test issues fixed in source,
  v0.2.1 built/signed/gate-green/VM-staged. Gate 1,400/1,400 @ `c9616c0`. (Handoff item 86
  in the historical doc has the full detail.)
- **2026-12-31:** v0.2.0 built/signed/staged; user manual test found 6 issues (see item 85);
  UT fix batch filed.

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