# FB-18 fix notes — honest no-op default (t_7b3dbe3d, F1/F2/F3)

UI-honesty only: no planner/session behavior, mode semantics, gates, or endpoint
defaults were changed. Frozen dirs untouched (`git diff --stat` empty for
Brain/Uia/Input/Safety/Voice; `ConnectionSettings.cs` untouched).

## F1 — onboarding states DryRun plainly
- New step **2 "Session modes — what each does"** in `OnboardingDialog`
  (was 3-step, now 4-step). Lists all four modes via
  `SessionModeDescriptions.Describe(...)`; DryRun explicitly says it is the
  **default** and **executes NOTHING**; Guide likewise. Ends with the switch hint.
- Welcome step (0) no longer says "sends no input until you opt in"; it now says
  a typed command like "open notepad" is **recorded, not run** in the default mode.
- DryRunPrimer step (now index 3) reminder: sample task only records — switch to
  Background to actually run it.
- `OnboardingStep` enum: `Modes = 2` added, `DryRunPrimer` renumbered 2→3
  (referenced by name only; `OnboardingStepNames` updated + test updated).

## F2 — active mode visible in main UI + discoverable selector
- New always-visible indicator row inside the Row-1 task-input grid:
  `ModeIndicator` TextBlock (`"Mode: DryRun — plan-only, nothing executed"` etc.)
  + `Change mode…` button that expands the Settings expander and focuses the
  Mode combo (`OnChangeModeButtonClicked`).
- `UpdateModeIndicator()` / `CurrentLiveMode()` in `MainWindow.xaml.cs`, called
  on startup, mode change, and drive-opt-in change. Hide the Change-mode button
  when the mode already executes.
- Mode-change status lines now say "(plan-only — nothing executes)" /
  "(executes)".

## F3 — failures/no-ops name mode + endpoint with next action
- `SessionModeDescriptions.NoOpNote/FailureNote/MaxTurnsNote/LooksLikeConnectionProblem`
  — single wording source, shared by onboarding and main window.
- `OnSessionFinished`: the 3-tuple switch now emits an honest note; status line
  always includes `| Mode: <mode>`. DryRun "Completed" →
  "Recorded in DryRun (plan-only) — nothing was executed. Switch to Background to
  run the plan for real." (This is the FB-18 "open notepad does nothing" case.)
- Connection-shaped errors → "Provider unreachable at <endpoint> — check your
  connection, then retry." Failures always name mode + endpoint; endpoint
  fallback text "(planner endpoint not configured)".
- MaxTurns note states plan-only consequence.
- **FB-3 regression guard (round-1 review fix):** `OnSessionFinished` now scrubs
  `result.Error` ONCE (`scrubbedError`) before composing `extraInfo`,
  `FailureNote` and `MaxTurnsNote` — raw provider error text can carry stored
  LLM/TTS API keys, so no display path shows it unscrubbed. `null` errors stay
  `null` (the scrub is null-safe). Pinned by
  `SessionModeDescriptionsTests.FailureNote_WithScrubbedError_DoesNotContainSecret`
  / `MaxTurnsNote_WithScrubbedError_DoesNotContainSecret` (key-shaped secrets the
  Brain/App scrubbers cover: `sk-`+≥20 alnum, `Authorization: Bearer …`,
  `token=/secret=` pairs).
- Not changed: replay-timeline `PhaseLabel` short labels (compact markers) — the
  honest detail lives on the status line.

## Files touched (all owned by this task)
- `src/CloudJump.App/Onboarding/SessionModeDescriptions.cs` (new)
- `src/CloudJump.App/Onboarding/OnboardingFlow.cs`, `OnboardingDialog.cs`
- `src/CloudJump.App/MainWindow.xaml`, `MainWindow.xaml.cs`
- `tests/CloudJump.App.Tests/OnboardingFlowTests.cs` (Modes title), `SessionModeDescriptionsTests.cs` (new, 21 cases)

## Note for orchestrator
`git status` also shows dirt NOT from this task (concurrent agents): `docs/PROPOSAL-coordinate-input-tests.md`,
`src/CloudJump.FixtureApp/MainWindow.xaml`, `tests/CloudJump.Brain.Tests/*`, `test-results*.xml`, `workspaces/` — leave to their owners.
