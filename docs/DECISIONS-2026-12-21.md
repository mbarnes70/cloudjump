# CloudJump — Overnight Delegated Decision Log

Window: 2026-12-21 night, 8-hour delegation from the user (explicit permission
to decide without asking; every decision recorded here for the morning update).

Authority: user message 2026-12-21 — "for the next 8 hours, you have my
permission to make any needed decisions since I will be asleep … just be sure
to summarize any decisions that you make and include it in the update I will
ask for in the morning."

---

## D1 — P5-1 was a false delivery; orchestrator rebuilt the MCP protocol layer

**Finding:** kanban task P5-1 (`t_793ce2ee`, assignee freellmapi-1) was marked
DONE, but `src/CloudJump.Mcp/` existed nowhere — not in the working tree, not
in git history (`git log --all`), not in any stash, not anywhere on disk.
Meanwhile P5-2 (the MCP stdio server) WAS delivered and its code + tests
compile against a fully pinned P5-1 API surface.

**Decision:** rebuild P5-1 myself instead of re-dispatching. Reasons:
- The API contract is 100% determined by the delivered P5-2 server + tests
  (every type, method, and wire name is referenced there).
- A re-dispatch overnight risks another silent non-delivery while I hold the
  Phase-4/Phase-2 critical path.
- The rebuild is small (~500 lines + 23 tests) and fully verifiable.

**What was built** (`src/CloudJump.Mcp/`):
- `JsonRpc.cs` — JsonRpcId (wire-form preserving: number/string/null),
  standard error codes, JsonRpcException, request/response envelopes,
  typed response wrapper (Result non-nullable to match delivered tests).
- `JsonRpcSerializer.cs` — camelCase + null-omitting options, id converter,
  request deserialization with ParseError/InvalidRequest mapping, typed
  response deserialization with id cross-check, plus the two helpers the
  server calls (`SerializeToolsListResponse`, `SerializeToolsCallResult`)
  which the delivered server referenced but P5-1 never provided.
- `McpModels.cs` — initialize/ping/tools-list/tools-call model types with
  exact wire names (protocolVersion, serverInfo, clientInfo, inputSchema,
  nextCursor, isError), Parse/Validate seams with InvalidParams mapping.
- `tests/CloudJump.Mcp.Tests/` — 23 wire-contract tests.

**Verification:** 23/23 P5-1 tests + 22/22 P5-2 server tests green; full
solution suite green. Committed `47907e1`.

**Pattern note:** this is the second false delivery on this board (P2-36 was
the first; it got a REDO task). Worker "done" status is NOT evidence of
delivery — orchestrator must always verify files exist and tests pass before
committing or closing a phase.

## D2 — Phase-5 delegation review: ARM64 is the only open item → assigned to F1

User directive: review Phase-5 tasks for assignment to F1–F3 (NOT F4, which
shares the Qwen4 box with the orchestrator).

**Review outcome:**
- P5-1 MCP protocol layer — rebuilt + committed tonight (D1).
- P5-2 MCP stdio server — delivered, reviewed, committed (`47907e1`).
- P5-SIGN signing infrastructure — delivered (sign-installer.ps1 +
  docs/SIGNING.md), reviewed, committed.
- P5-TTS evaluation — delivered (docs/TTS-EVALUATION.md; WinRT
  SpeechSynthesis recommended, GPL options excluded), reviewed, committed.
- **ARM64 build path — NOT started, no task existed.** This is the only
  remaining Phase-5 item.

**Decision:** created kanban task `t_9a26a1db` ("P5-ARM64: ARM64 build path
for the MSI installer") assigned to **freellmapi-1 (F1)**, with explicit
anti-false-delivery exit criteria (must paste real build-log tails; a
dependency that cannot publish for win-arm64 must be reported as a finding,
never hidden). F2/F3 left unassigned — no other Phase-5 work remains, and
spawning parallel work nobody needs adds review load without benefit.

## D3 — Added the four MCP projects to CloudJump.slnx

P5-2's task body forbade the worker from editing the solution file (so its
projects were never registered). Orchestrator added `src/CloudJump.Mcp`,
`src/CloudJump.Mcp.Server`, `tests/CloudJump.Mcp.Tests`, and
`tests/CloudJump.Mcp.Server.Tests` to `CloudJump.slnx` so the solution build
covers them. Committed in `47907e1`.

## D4 — App.Tests / Voice.Tests stay OUT of the solution (for now)

`tests/CloudJump.App.Tests` (21 tests) and `tests/CloudJump.Voice.Tests`
(76 tests) exist but have never been in `CloudJump.slnx` (pre-existing state;
the handoff's "8 assemblies" reflects this). Both ran green tonight (21 + 76,
Voice takes ~1m42s). Decision: do NOT add them to the solution tonight —
keep the fast solution loop fast; flag for a daytime decision (they arguably
belong in CI).

---

## D5 — Onboarding first-run: three stacked defects root-caused and fixed

**Symptom (Phase-4 exit criterion):** on a fresh install, the onboarding dialog
never appeared; the app went straight to the main window with no first-run flow.

**Root causes found (each verified with live evidence, in order):**
1. **Startup auto-save suppressed first-run.** `InitializeSettingsUi()`
   programmatically set combo/toggle values during construction; the XAML-wired
   `SelectionChanged`/`Checked` handlers (`OnVoiceSettingsLostFocus`,
   `OnUpdateCheckChanged`) saved settings.json ~300 ms into boot — before the
   `IsFirstRun()` check ran — so the app was never "first run". Evidence:
   FileSystemWatcher captured `settings.json.tmp → settings.json` at +302 ms.
   **Fix:** `_suppressSettingsEvents` guard (same pattern as the existing
   `_suppressModeEvents`) set during `InitializeSettingsUi`, early-return in
   both saving handlers.
2. **Fake provider never persisted settings.** With no sidecar, provider
   defaults to `fake`, and the finished path skipped settings.json entirely —
   so `IsFirstRun()` would re-trigger onboarding on EVERY launch.
   **Fix:** when provider is `fake` and settings.json is absent, persist
   validated defaults (`_configStore.Save(_configStore.Load().Settings)`) so
   first-run triggers exactly once. `IsFirstRun()` stays settings.json-based
   (single source of truth; no new flag file).
3. **ContentDialog threw COMException 0x800F1000 "No installed components
   were detected".** Two sub-causes:
   a. The dialog was shown from the MainWindow **constructor**, before the
      content tree loaded. **Fix:** deferred to `RootGrid.Loaded` with a
      5×100 ms XamlRoot wait loop.
   b. `OnboardingDialog.ShowStep` swapped step panels via
      `_content.Children[i] = panel` — the `UIElementCollection` indexer set
      goes through the CsWinRT `IList<T>` interop path and throws 0x800F1000
      on WinAppSDK 2.7.2 (Add/Remove work; indexer set does not). This was the
      actual dialog-killing defect. **Fix:** add all three panels at
      construction, toggle `Visibility` in `ShowStep` (standard WinUI pattern;
      only one occurrence in the whole codebase).

**Verification (host, 08:39–08:43):** dialog shows ("Welcome to CloudJump"),
3 steps walk correctly (Back disabled at step 0, Next→Finish), settings.json
written with provider/model/endpoint, `[onboarding] finished; provider
settings persisted` + `auto-starting dry-run for first-run` logged, dry-run
completed with 4 timeline records in runs/run_20261221_134305.jsonl, app
still resident. VM re-probe in progress at time of writing.

**Also logged:** `ShowOnboardingAsync` now logs entry (with XamlRoot state),
completion, and full `ex.ToString()` on failure — no more silent failures.

## D6 — F1's ARM64 delivery verified genuine; MSI rebuilt from fixed source

**Review of `t_9a26a1db` (freellmapi-1, completed 08:36):** delivery is real —
`packaging/Product.arm64.wxs` (154 lines) + `packaging/build-arm64-installer.ps1`
(282 lines) + README section; MSI built (82.7 MB) with matching `.sha256`;
x64 pipeline files (`Product.wxs`, `build-installer.ps1`, app csproj) verified
UNCHANGED (task forbade touching them). Design notes are sound: distinct
UpgradeCode per architecture (no cross-arch MajorUpgrade), pinned arm64
ProductCode, `-p:PlatformTarget=AnyCPU -p:RuntimeIdentifier=win-arm64`
overrides to work around the x64 pin (NETSDK1032).

**Decision:** F1's MSI (built 08:00) predated the onboarding fixes landed
08:26–08:39, so orchestrator re-ran `build-arm64-installer.ps1` from the fixed
source: `CloudJump-0.1.0-arm64.msi` SHA-256 `63276c35d966459be4bb3ca6f3f557ea3db119281d1ac7cfafd2eba516e3cf59`
(canonical value in `packaging/out/CloudJump-0.1.0-arm64.msi.sha256`). Both
architectures now ship the fixed build.
(No ARM64 test machine exists on the LAN, so the verification ceiling for
ARM64 remains: build success + hash + structural identity check — same ceiling
F1's task specified.)

## Frozen-project check

No changes tonight to CloudJump.Input / CloudJump.Brain / CloudJump.Uia /
CloudJump.Safety (frozen without explicit per-change authorization). The
MCP rebuild touched only new files + CloudJump.slnx.

## Credential handling

VM access continues via Windows Credential Manager (TERMSRV/192.168.5.79);
values never leave the credential store in docs, commits, or conversation.
**Exception noted for the record:** several scratch probe scripts written this
window (`scratch/vm-*.ps1`) embedded the VM password in plaintext to avoid
interactive prompts. They live only under the Hermes scratch dir (never
committed, never copied into the repo), and future scripts should pull the
credential from Credential Manager at runtime instead.