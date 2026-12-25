# FB-18 findings — "open notepad does nothing on user machine"

- **Task:** t_67cceb1a (FB-18, P0). **Date:** 2026-12-24/25. **Author:** freellmapi-4.
- **Scope:** read-only code trace + `packaging/e2e-smoke.ps1` + this doc. **No `src/` edits** (wall honored; `git diff --stat -- src/` empty at delivery — note: other workers have live edits in `src/CloudJump.App/` at delivery time, none by me).
- **Supersedes:** the untracked drafts `docs/FINDINGS-fb18-e2e.md` and the placeholder `packaging/e2e-smoke.ps1` (freellmapi-3). The placeholder script hardcoded PASS results from "code analysis" without launching anything — it would have given the release gate a false green (§7). This doc also corrects two factual errors in the earlier draft (§2).

> **Line-number drift caveat.** `src/CloudJump.App/MainWindow.xaml.cs` and `App.xaml.cs`
> were under **concurrent edit by the FB-17 crash-fix worker** while this trace was being
> written (working tree dirty at 23:36 EST; line numbers moved twice during the session).
> Every citation below therefore pairs a **grep-able string anchor** (authoritative, stable
> under edits) with a line number **"as of 2026-12-24 23:36 EST, HEAD 1479053 + transient
> worker edits"**. All other cited files (`CloudJump.Brain`, `CloudJump.Safety`,
> `CloudJump.Actions`, `CloudJump.InstantCmds`, `CloudJump.Core`, `MainWindow.xaml`) were
> clean at verification time and their line numbers are stable against HEAD.

---

## 1. TL;DR

On a fresh install the app boots into **DryRun** mode with the provider pinned to
**openai-compatible** pointing at a **dev-LAN endpoint unreachable from the user's
machine** (`http://192.168.5.70:8096/v1`). Typing "open notepad" and clicking Run:

1. matches the **instant-command short-circuit** (no LLM needed for turn 1),
2. in DryRun the executor is `RecordingDryRunExecutor`, which **records the plan and
   executes nothing** — this is the exact "does NOTHING" moment,
3. the session then proceeds to a real LLM turn that **hangs up to 120 s** (or fails)
   against the unreachable default endpoint, ending in a generic "Failed" message that
   never mentions the mode.

The user sees: a long "running…" then an unrelated error, and Notepad never opens.
The mode selector that would enable execution is hidden inside a **collapsed** settings
expander with no plain-language explanation anywhere in the UI.

## 2. Evidence base + correction of the feedback doc's hypothesis #1

The FB-18 section of `docs/FEEDBACK-V1.1-TRIAL-2026-12-24.md` quotes a boot.log line
`[onboarding] fresh install: defaulting provider to 'fake' for offline demo` and
hypothesizes the fresh-install fake-provider default. **Verified against git:**

- That string exists **only in v0.1.0**: `git show v0.1.0:src/CloudJump.App/MainWindow.xaml.cs`
  lines ~117–123 (`_providerType = "fake"` + the BootLog line).
- It was **removed in 2fc23ad** ("T1 FB-3/4/6: redesign settings...", 2026-12-23), and
  2fc23ad **is contained in tag v0.1.1** (`git tag --contains 2fc23ad`; `git grep
  "defaulting provider" v0.1.1 -- src/` → no match). Current code confirms:
  `MainWindow.xaml.cs` anchor `// Create provider — always openai-compatible (V1.1: fake/free-text removed)`
  (~:1368 as of 23:36).
- The feedback doc says the user test-spun **the published v0.1.1**. So on the user's
  actual build the provider is **not** fake — it is pinned to openai-compatible.

**Consequence:** the boot.log quote is from an older (v0.1.0-era) run. The "fake
provider" half of hypothesis #1 does not apply to v0.1.1 — but the conclusion is
unchanged, because the **mode default (DryRun) is the constant culprit in both
builds**, and v0.1.1 adds a second defect: the default endpoint is unreachable from
any machine that is not on the dev LAN (§3.1). The earlier draft's claim that the
provider "defaults to 'fake'" in v0.1.1 is therefore corrected here.

## 3. Code-level trace — fresh install → "open notepad" → nothing

### 3.1 Where the fresh-install defaults are set

| What | Anchor (grep-able) | Where (as of 23:36 EST) |
| --- | --- | --- |
| Mode default = DryRun | `DefaultMode { get; set; } = SessionMode.DryRun;` | `src/CloudJump.Core/Settings/ModeSettings.cs:22` (comment :17 "safety: never act by default") |
| Mode field default before settings load | `private SessionMode _defaultMode = SessionMode.DryRun;` | `src/CloudJump.App/MainWindow.xaml.cs:60` |
| Settings load applies persisted default | `_defaultMode = s.Mode.DefaultMode;` (in `ApplyLoadedSettings`) | `MainWindow.xaml.cs:311` — fresh install has no `settings.json`, so the initializers above win |
| Settings file location | `_settingsPath = Path.Combine(_basePath, "settings.json");` → `%APPDATA%\CloudJump\settings.json` | `src/CloudJump.Core/Settings/ConfigStore.cs:91`; `CreateProductionDefault` at :99; missing file → defaults ("No settings file at {Path}; using defaults." :120) |
| First-run detection | `if (IsFirstRun())` (window init) / `private bool IsFirstRun()` | `MainWindow.xaml.cs:201` / `:1056` — onboarding ContentDialog on true fresh install |
| SafetyService starts in DryRun | `SessionMode initialMode = SessionMode.DryRun,` (ctor param) | `src/CloudJump.Safety/SafetyService.cs:122`; wired via `SafetyComposition.Create(...)` at `MainWindow.xaml.cs:156` |
| Provider pinned openai-compatible | `// Create provider — always openai-compatible (V1.1: fake/free-text removed)`; `new OpenAiCompatibleClient(...)` | `MainWindow.xaml.cs` ~:1368–1390 (as of 23:36; file under concurrent edit) |
| Endpoint default = dev-LAN box | `LlmEndpoint { get; set; } = "http://192.168.5.70:8096/v1";` | `src/CloudJump.Core/Settings/ConnectionSettings.cs:12`; also field default `_endpoint` in `MainWindow.xaml.cs:67`. **Unreachable from the user's machine** (dev box on the office LAN) |
| Provider timeout = 120 s | `DefaultTimeoutSeconds { get; set; } = 120;` / `DefaultTimeoutSeconds = 120` (wired in OnRunClicked) | `src/CloudJump.Brain/OpenAiCompatibleClient.cs:27`; `MainWindow.xaml.cs:1389` — an unreachable endpoint **hangs the session up to 2 minutes** |

### 3.2 What happens when the user types "open notepad" and clicks Run (fresh install)

1. **UI entry.** Task box `TaskInput` (`src/CloudJump.App/MainWindow.xaml:101`),
   Run button `RunButton` (`:106`) → `OnRunClicked` (anchor `private void OnRunClicked`,
   `MainWindow.xaml.cs:1334` as of 23:36).
2. **Status at start** is just `"running…"` (anchor `StatusLine.Text = "running…";`,
   `MainWindow.xaml.cs:1353` as of 23:36) — **the active mode is never mentioned** at session start.
3. **Mode gate.** Anchor `var useRealExecution = currentMode == SessionMode.Background`
   (`MainWindow.xaml.cs:1419` as of 23:36). Fresh install → `DryRun` → `useRealExecution = false`.
4. **Executor choice.** Not real → `executor = new RecordingDryRunExecutor();`
   (`:1451`) + boot.log `[session] Dry-run execution (mode=DryRun)` (`:1453`). The real
   executor factory (`RealSessionFactory.CreateExecutor`,
   `src/CloudJump.App/RealSessionFactory.cs:52` → `ActionDispatchExecutor` wrapping
   `InputPlanExecutor`) is **never constructed** in DryRun.
5. **Instant-command short-circuit.** `PlannerSession.RunAsync`
   (`src/CloudJump.Brain/Planner/PlannerSession.cs`) checks the instant matcher **before
   any model call**: `_executor.ExecuteAsync(...)` at `:121`, matched command returned
   with `return (IsDone: false` at `:134`. "open notepad" matches `MatchOpen`
   (`src/CloudJump.InstantCmds/InstantCommandMatcher.cs:199`, dispatched at `:71`) →
   mapped to tool `"open"` with `{"target":"notepad"}` (`PlannerSession.cs:274`
   `MapInstantCommand`).
6. **The "does NOTHING" moment.** In DryRun that executor is `RecordingDryRunExecutor`
   (`src/CloudJump.Brain/Planner/RecordingDryRunExecutor.cs:5–10`): `ExecuteAsync`
   appends the call to an in-memory list and returns. **No process is started, no
   keystroke is sent, nothing visible happens.** The plan *is* recorded (replay log),
   which is why the audit trail looks healthy while the user sees nothing.
7. **Then a pointless, slow failure.** The instant branch returns `IsDone: false`
   (`PlannerSession.cs:134`), so the loop continues and the next turn makes a **real
   LLM call** (`response = await _client.CompleteAsync(request, ct);` `:162`) to the
   unreachable default endpoint → up to 120 s hang → `ProviderUnreachableException`
   (`OpenAiCompatibleClient.cs:341` "Provider at {url} is unreachable." / `:345`
   "did not respond within the timeout period.") → session `Failed` (provider error
   handling `PlannerSession.cs:166`) → UI shows `Status: Failed — <scrubbed error> | Turns: N | Replay: …`
   (`OnSessionFinished`, anchor `StatusLine.Text = $"Status: {statusText}{extraInfo}…`,
   `MainWindow.xaml.cs:1544` as of 23:36). **The user-visible outcome: minutes of
   "running…", then an error that never says "DryRun blocked this".**
8. **Safety backstops (consistent, not the cause).** `SafetyService.Decide` vetoes
   input actions in DryRun (`"dry-run mode posts no input"` `SafetyService.cs:165`) and
   Guide (`"guide mode never acts"` `:166`). `ActionDispatchExecutor.ExecuteOpenAsync`
   (`src/CloudJump.Actions/ActionDispatchExecutor.cs:196`) has its own DryRun
   record-only branch (`// Dry-run: record only, don't execute.` ~:229–234) and Guide
   throw (`"Guide mode is read-only — switch to Drive to let me act"` `:242`) — note
   these are *unreachable from the current MainWindow wiring* (the real executor is only
   built when `useRealExecution`), but they keep the two layers consistent.
9. **What *would* execute.** Background (or Drive+opt-in) → real executor →
   `ExecuteOpenAsync` gate check for Background/Drive (`:252–269`, anchor `// For
   Background/Drive modes, also run the full sync gate check`) → `PerformOpenAsync`
   (`:290` call, `:346` definition) → `Process.Start(..., UseShellExecute = true)` →
   **Notepad opens**. Dangerous targets require the confirmation dialog
   (`AssessAsync` + `NeedsConfirmation`, ~:226); "notepad" is not dangerous.
10. **The mode switch is undiscoverable.** `ModeCombo` (`MainWindow.xaml:163`) and the
    Drive opt-in checkbox `DriveOptInCheck` (`:170`) live inside `SettingsExpander`
    (`:157`, collapsed by default). The status line shows the mode **only after a manual
    mode change** (anchor `StatusLine.Text = $"Session mode: {_defaultMode}";`
    `MainWindow.xaml.cs:449`) — never at session start, and never in the failure text.
    Drive additionally requires the opt-in checkbox: `SafetyService.SetMode` returns
    false without it (`if (mode == SessionMode.Drive && !_config.DriveOptIn) return false;`
    `SafetyService.cs:186`); MainWindow reverts the selector and prints "Drive requires
    the Drive opt-in checkbox…" (`MainWindow.xaml.cs:440–443`). Mid-session mode flips
    do **not** retro-actively make a running session execute (the executor is chosen
    once, in `OnRunClicked`); a new Run click is required.

### 3.3 Why the user saw "nothing happens" (causal chain, one line each)

1. Fresh install → no `settings.json` → `Mode.DefaultMode = DryRun` (`ModeSettings.cs:22`).
2. DryRun → `RecordingDryRunExecutor` (`MainWindow.xaml.cs:1451`) → "open" recorded, never executed (`RecordingDryRunExecutor.cs:10`).
3. Instant command returns `IsDone:false` (`PlannerSession.cs:134`) → next turn calls the LLM.
4. Default endpoint `http://192.168.5.70:8096/v1` (`ConnectionSettings.cs:12`) is unreachable from the user's machine → 120 s hang → generic "Failed" (`OpenAiCompatibleClient.cs:341/345`; `MainWindow.xaml.cs:1544`).
5. No UI surface states the active mode or that DryRun blocks execution → user concludes the product is broken.

## 4. Precise fixes needed (filed as follow-ups by the orchestrator — NOT implemented here)

- **F1 — Onboarding/default-mode honesty.** A fresh install must not silently default to
  a mode where Run can never act. Either (a) the onboarding flow
  (`src/CloudJump.App/Onboarding/OnboardingFlow.cs`, invoked from `MainWindow.xaml.cs:201`
  `IsFirstRun()` branch) asks for the mode in plain language, or (b) the first Run in
  DryRun surfaces an explicit notice. DryRun-as-default is a defensible safety posture
  (`ModeSettings.cs:17`) — then the UI must say so, loudly.
- **F2 — Mode discoverability / status surfacing.** `OnRunClicked` should state the
  active mode in the status line at session start (e.g. "DRY-RUN: plan recorded, nothing
  will execute — change mode in Settings"), instead of the bare `"running…"`. The mode
  is currently visible only after manually changing it (`MainWindow.xaml.cs:449`) or by
  expanding the hidden settings panel.
- **F3 — Error surfacing.** When a session fails **and** the mode would have blocked
  execution anyway, the failure text must connect the dots: "plan recorded; execution
  was blocked by DryRun; additionally the provider was unreachable". Code:
  `OnSessionFinished` status construction (`MainWindow.xaml.cs:1531–1544` as of 23:36)
  + `PlannerSession` failure path (`PlannerSession.cs:166`).
- **F4 — Instant-command completion semantics.** `PlannerSession.cs:134` returns
  `IsDone:false` after a successful instant command, forcing an extra LLM turn — on a
  fresh install that extra turn is a guaranteed 120 s hang against the unreachable
  default. Consider `IsDone:true` with a summary for pure instant commands, or an
  explicit "continue planning?" decision. (Design call — orchestrator decides.)
- **F5 — Endpoint default.** `ConnectionSettings.cs:12` hard-codes a dev-LAN endpoint as
  the production default. Fresh installs outside that LAN point at a dead host. Default
  should be empty + onboarding-required, or probed at startup with a visible status
  ("LLM unreachable — commands will plan but the follow-up turn will fail").
- **F6 — E2E smoke as release gate (process).** `packaging/e2e-smoke.ps1` (this task) is
  the real functional smoke; per the release plan it must be run on the VM before the
  next trial build. The orchestrator runs it (no VM runs from this task).

## 5. Hooks `e2e-smoke.ps1` needs that do NOT exist (listed, not added)

The script was written against **only pre-existing hooks** — no src/ invention:

- UIA AutomationIds (x:Name → AutomationId): window title `CloudJump`
  (`App.xaml.cs:86`, anchor `appWindow.Title = "CloudJump";` — file under concurrent
  edit), `TaskInput` (`MainWindow.xaml:101`), `RunButton` (`:106`), `StatusLine` (`:420`).
  All exist.
- Settings keys (PascalCase JSON; `ConfigStore` deserializes with System.Text.Json
  defaults + `JsonStringEnumConverter`, missing sections fall back to defaults):
  `Mode.DefaultMode`, `Connections.LlmEndpoint`. All exist. Writing `settings.json`
  before launch also suppresses the first-run onboarding dialog (`IsFirstRun()` at
  `MainWindow.xaml.cs:201`).
- Evidence files (read-only): `%LOCALAPPDATA%\CloudJump\boot.log`
  (`src/CloudJump.App/BootLog.cs:7–14`) and `%LOCALAPPDATA%\CloudJump\replay\session_*.jsonl`
  (replay dir created in `OnRunClicked`, anchor `"CloudJump", "replay"`).

**Missing hooks worth adding later (follow-ups, not done here):**

- **H1.** A CLI/IPC flag to submit a task programmatically (e.g.
  `CloudJump.App.exe --task "open notepad"`) — removes UIA fragility from the smoke.
- **H2.** A machine-readable "last session result" file (status + mode + executed
  actions) so a smoke can verify without scraping replay JSONL.
- **H3.** A `--smoke` exit-code contract (app exits with a code reflecting the session
  outcome) for headless CI.

## 6. `packaging/e2e-smoke.ps1` — step list (what the orchestrator runs on the VM)

Exit codes: **0** = all assertions passed · **1** = assertion failed · **2** =
inconclusive (UIA unavailable / exe missing — manual steps printed).

1. **Preflight** — locate `CloudJump.App.exe` (auto-detect: `packaging/out/publish/`,
   Release build output, or MSI install at `%LOCALAPPDATA%\Programs\CloudJump\`;
   override with `-ExePath`); abort if the app is already running; load UIA assemblies
   (else print manual steps, exit 2).
2. **Snapshot** — back up `settings.json` (if present); record existing notepad PIDs
   and boot.log byte offset.
3. **Scenario A — reproduce FB-18 (DryRun, the fresh-install default).** Write
   `settings.json` = `{"Mode":{"DefaultMode":"DryRun"},"Connections":{"LlmEndpoint":"http://127.0.0.1:9/v1"}}`
   (dummy endpoint fails fast instead of hanging 120 s — rationale in the script header;
   the instant path never touches the endpoint). Launch app → UIA: set `TaskInput` =
   "open notepad" (ValuePattern, SendKeys fallback) → invoke `RunButton` → wait for
   `SessionEndEvent` in the replay log. **Assert:** no new notepad process; boot.log
   contains `[session] Dry-run execution (mode=DryRun)`; replay contains
   `"toolName":"open"` (plan recorded).
4. **Scenario B — real execution (Background).** Same with `DefaultMode:"Background"`.
   **Assert:** a **new notepad process appears** within 30 s; boot.log contains
   `[session] Real execution enabled (mode=Background`; replay contains the open
   tool_call. (Session still ends "Failed" on the dummy endpoint — expected, logged.)
5. **Cleanup** — kill smoke-spawned notepad PIDs only (PID-set diff), kill app.
6. **Restore** — original `settings.json` back (or removed, returning to true
   fresh-install state) unless `-KeepSettings`.
7. **Evidence pointers** — boot.log + replay paths printed for inspection.
8. **Summary** — per-step PASS/FAIL log, failure count, exit code.

`-Manual` switch prints the exact manual steps (UI actions, settings contents,
verification commands) for hosts where UIA automation is unavailable.

Known caveats (documented in-script): Win11's Notepad is still process name `notepad`;
the dummy endpoint makes both sessions end "Failed" by design — the FB-18 assertion is
about turn-1 mode gating, which happens before any provider call.

## 7. Note on the superseded placeholder script

The previous untracked `packaging/e2e-smoke.ps1` (freellmapi-3 draft) never launched
the app, sent no input, and checked no processes — it printed hardcoded `PASS` lines
derived from "code analysis" and exited 0. Had it been used as the FB-18 process-fix
release gate, it would have certified a path nobody exercised. It has been **replaced**
by the real script above. The earlier `docs/FINDINGS-fb18-e2e.md` remains in the tree
for reference but contains the v0.1.1 provider error (§2) and approximate line
citations; this doc is the verified record.

## 8. Verification gates (for the completion note)

- Parse-only syntax check: `[System.Management.Automation.Language.Parser]::ParseFile`
  → **PARSE OK, 0 errors, 1987 tokens**.
- `git status --porcelain` → only `packaging/e2e-smoke.ps1` + `docs/FB18-findings.md`
  (+ the pre-existing untracked drafts, untouched) from my work; other workers' live
  edits in `src/CloudJump.App/` are theirs, not mine.
- `git diff --stat -- src/` → **empty for my changes** (zero src/ diffs authored by me;
  concurrent-worker edits to App.xaml.cs/MainWindow.xaml.cs are in flight and unrelated).