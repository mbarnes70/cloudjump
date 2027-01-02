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

**Last updated: 2027-01-02 02:15 ET**

| Field | Value |
|---|---|
| Project | CloudJump — voice-driven desktop automation (WinUI 3 app + planner + safety gate) |
| Repo | `C:/Users/mbarn/cloudjump`, branch `main`, remote `github.com/mbarnes70/cloudjump` (PUBLIC) |
| HEAD | `32c5eaa` + this doc commit — local ahead of origin (push at next milestone) |
| Current version | **0.2.2** (csproj = single source of truth; ProductCode is version-derived). 0.2.1 superseded. |
| Orchestrator | Hermes profile `local-model---boss` (this session's rules live in its MEMORY/skills) |
| Worker roster | freellmapi-1/2/3 (full tasks), freellmapi-4 (light only, shares Qwen4 inference box), freellmapi-5 RETIRED. Kanban board: `hermes kanban --board cloudjump` |
| Live published release | **v0.1.0** (v0.1.1 also published 2026-12-24; see doc map). 0.2.2 is built+signed, VM-staged — **NOT published** (D-41) |

## 2. Current state (snapshot)

- **ACTIVE: remediation batch (orchestrated from docs/REMEDIATION-PLAN-2027-01-01.md +
  the Antigravity review at C:/Users/mbarn/Downloads/cloudjump_code_review.md).**
  Core wave DONE + committed: CJ-P0-1/P0-2 (Brain tool-call parsing + chat history,
  `3cca159`), CJ-P0-3 (Input move+focus, `3cca159`), CJ-P0-4+CJ-P1-5/P1-12 (Uia runtime ID
  + unified snapshot, `b4d3bec`), User#3 (instant-cmd multi-step deferral, `79483d7`),
  CJ-P1-2 (whole-word keywords, `c9e8ac5`).
- **Safety hardening COMMITTED `b71caf2`** (t_c2ae6761, freellmapi-2; orchestrator-verified:
  build 0 warnings, Safety.Tests 165/165): CJ-P1-1 hook-thread decoupling via new
  InputEventPump (bounded drop-oldest channel) + 5 s watchdog with HookLost fail-closed;
  CJ-P2-7 per-start state (stale-abort latch fixed); CJ-P1-11 dangerous-open widened
  (extensions, bare LOLBin names, URI-path extraction, trailing dot/space normalization);
  CJ-P1-2 gate guard: OpenDangerous/Credentials/Pay NEVER auto-proceed.
  Worker-flagged follow-ups: CJ-P2-11 now filed (t_b32d8ca5); MCP CreateFake
  default-deny still needs a card.
- **Wave-2 progress (2027-01-01 evening):** t_c2ae6761 (Safety) committed `b71caf2`
  (165/165); t_3aa15ceb (Voice: CJ-P2-13 computed IsReady + SttHealthCheck + TTS
  NotConfigured) committed `b48c279` (Voice.Tests 164/164; VoiceSession.cs CJ-P1-9 held
  back — belongs to t_0c7876c5); t_d7ddaa4b (App/WiX: uninstall data prompt, Show tour /
  Reset data, confirmation-preview relabel) committed `39f03fe` (App.Tests 255/255, WiX
  compile OK; NOTE: 2x WIX1163 VBScript-deprecation warnings — follow-up candidate to
  replace the uninstall-prompt CAs with a WiX-native mechanism); **t_1619d569 (Brain
  hardening: CJ-P2-15/17 lenient success parse + per-request auth, CJ-P3-1/2 shared
  JsonSerializerOptions + disposal, CJ-P3-12 gate subscriber-fault containment) committed
  `07b0f92`** (orchestrator-verified: Brain build 0 warnings, Brain.Tests 291/291, Safety
  build 0 warnings, Safety.Tests 167/167).
- **Wave-2 continued (2027-01-01 ~20:50):** t_0c7876c5 (CJ-P1-8/9/10 restartable
  capture + per-turn CTS + mic drain/use-after-free) COMMITTED `09d34a2`
  (orchestrator-verified: Capture build 0W, Capture.Tests 79/79, Voice build 0W,
  Voice.Tests 175/175). t_e12267aa (CJ-P2-14 whisper hash-manifest + zip-slip)
  COMMITTED `abda3e0` (Voice.Tests 175/175 incl. new manifest/zip-slip tests).
- **MCP hardening COMMITTED `72c65b6`** (t_d351cde0, freellmapi-2; orchestrator-verified
  after the sibling Input/Capture compile gate cleared: Mcp.Server build 0W/0E,
  Mcp.Server.Tests 62/62 — one load-flake on first run, re-run + isolated pass confirm
  green): CJ-P1-13 real planner CLI config (McpHostArgs: --endpoint/--model/--api-key-env/
  --timeout, explicit FAKE-vs-REAL stderr banner, stdout reserved for JSON-RPC) +
  CJ-P2-16 (single real-input session enforced in McpSessionManager under a lock,
  target window resolved ONCE at session start via new McpTargetResolver — decimal HWND
  or process name — and pinned, dead CaptureService removed). Run 502 closed by
  orchestrator post-integration.
- **Wave-4 commits (2027-01-02 00:00-00:10, orchestrator-verified in an isolated
  worktree at HEAD+diff because sibling Uia WIP was mid-edit and breaking in-tree
  builds):** t_f015129f (CJ-P3-5 Voice single-buffer audio + CJ-P3-6 Actions capped
  settle/pacing delays) COMMITTED `7c74616` (Voice.Tests 178/178, Actions.Tests
  71/71, both builds 0W/0E); t_872e7cac (CJ-P1-3 remainder: DoubleClick/RightClick +
  modifier chords, guard preserved) COMMITTED `4f3c764` (Input.Tests 132/132, 0W/0E).
- **Wave-5 commits (2027-01-02 01:40-02:10, orchestrator-verified):** t_54fff5ae
  (CJ-P2-8 EgressGuard, Brain+App) COMMITTED `7ca891b` (Brain 298/298, App 271/271,
  Safety 167/167, worktree gate); t_391e4814 (CJ-P1-3 follow-up Brain wiring)
  COMMITTED `14aa2b2` (Brain 298/298); t_6872ea95 (CJ-P3-10 UiaExporter shared
  adapter) COMMITTED `fb01d52` (Uia 52/52, 0W/0E); t_9270fc7f (WIX1163 managed
  uninstall CA) COMMITTED `a2fbe70` (independent wix build x64+arm64 exit 0,
  0 WIX1163); t_bd78085c (CJ-P2-5R Capture codec cache + pool recreate)
  COMMITTED `32c5eaa` (Capture 112/112, 0W/0E).
- **Wave-6 commits (2027-01-02 03:00-03:10, orchestrator-verified):** t_50972f37
  (CJ-P2-2R scroll >6 relative decomposition, no absolute percent jump) COMMITTED
  `b7aae42` (Input build 0W, Input.Tests 156/156); t_d42cb618 (CJ-P2-13R Voice
  Job-Object containment + Detach PID + silent-exit Crashed) COMMITTED `3a793b2`
  (Voice build 0W, Voice.Tests 185/185). Brain WIP in tree = t_ebc7e90f (running).
- **RUNNING:** t_ebc7e90f (freellmapi-1, CJ-P1-3F chord symbol keys ctrl+=/ctrl+-
  for zoom InstantCmds — discovered during t_391e4814 verification, pre-existing
  gap; WIP in tree: InputPlanExecutor.cs + InputPlanExecutorTests.cs).
  freellmapi-2/3/4 IDLE — full Antigravity P2/P3 audit (00:05) confirms NO unfiled
  backlog remains; workers wait for the endgame (full-solution gate + test MSI +
  VM test once t_ebc7e90f closes).
- **Endgame readiness:** VM 192.168.5.79:5985 (WinRM) re-probed reachable 03:05 ET.
- **Wave-3 commits (2027-01-01 ~22:00-22:25, orchestrator-verified):**
  t_60b4aa68 capture correctness batch COMMITTED `396cdc8` (Capture 112/112, 0W —
  CJ-P2-4 monitor RECT edge→extent, CJ-P2-6 gating threshold 32→6 configurable,
  CJ-P2-9 refused-window masking in the production GDI path, CJ-P2-10 EnumWindows
  Z-order occlusion subtraction);
  t_b32d8ca5 updater TOCTOU COMMITTED `b93a8fe` (App.Tests 267/267, 0W — CJ-P2-11
  FileShare.Read pin + rehash-before-msiexec + Authenticode signer check, CJ-P2-12
  streaming download, CJ-P3-7 non-blocking AppFrameProvider.Dispose);
  t_9a3dc4cd input correctness batch COMMITTED `8351b36` (Input.Tests 115/115, 0W —
  CJ-P2-3 WM_CHAR background typing, CJ-P3-8 coord off-by-one via extent-1,
  CJ-P3-9 keyboard-layout honesty, CJ-P3-11 ConcurrentDictionary caches).
- **Backlog audit @ HEAD (2027-01-02 00:05):** FULL Antigravity P2/P3 audit complete —
  see section 3. CJ-P3-10 UiaExporter remainder is t_6872ea95 (running); the
  `GetIUnknownForObject` leak is gone from src. WIX1163 = t_9270fc7f (queued).
- **ENDGAME:** all backlog done+verified+committed → full-solution gate (per-project
  counts, 0 warnings) → ONE test MSI (x64) signed per windows-msi-release skill →
  VM 192.168.5.79 clean-install test. **Do NOT publish (D-41).**
- Prior 0.2.2 state (still true): MSI built/signed at `7cba596`, VM-staged, app running on
  VM for user test; gate was GREEN 1,400/1,400 at `c9616c0`.

## 3. Pending / open items (check off as they close)

- [x] **Wave-3 verifications:** t_60b4aa68 (`396cdc8`), t_b32d8ca5 (`b93a8fe`),
  t_9a3dc4cd (`8351b36`), t_d351cde0 (`72c65b6`) DONE+committed.
- [x] **File remaining backlog:** DONE — full Antigravity P2/P3 audit completed
  2027-01-02 00:05 against HEAD: nearly all items already fixed (explicit CJ-xx
  comments verified at anchors). Three genuine residuals FILED: t_d42cb618
  (CJ-P2-13R: Job-Object + Detach PID + silent-exit Crashed, Voice),
  t_50972f37 (CJ-P2-2R: scroll amount >6 absolute-percent fallback, Input),
  t_bd78085c (CJ-P2-5R: GraphicsCaptureFrameSource codec-cache/pool-recreate,
  LIGHT, Capture — unused in production). Baselines recorded on cards: Voice 178,
  Input 132, Capture 112.
- [x] **Wave-6 verifications (2027-01-02 03:00-03:10):** t_50972f37 (`b7aae42`,
  Input 156/156) and t_d42cb618 (`3a793b2`, Voice 185/185) DONE+committed.
  t_bd78085c was already committed `32c5eaa` (wave 5).
- [ ] **ENDGAME:** t_ebc7e90f (chord symbol keys, freellmapi-1) is the LAST open
  task. When it lands: verify+commit → full-solution gate → test MSI (x64) → sign →
  VM clean-install test. NOT published (D-41 needs explicit user go-ahead).
- [ ] Housekeeping (low priority): gate worktree cleanup after endgame; push local commits
  to origin at the next milestone.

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