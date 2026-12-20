# CloudJump Onboarding – First-Run Sequence

What a user sees, in order, when launching CloudJump on a **fresh profile**
(neither `%APPDATA%\CloudJump` nor `%LOCALAPPDATA%\CloudJump` state exists).
Use this as the VM-verification script. Verified against the actual code:
`MainWindow.xaml.cs` (first-run trigger, auto-start),
`Onboarding/OnboardingDialog.cs` (the 3-step dialog),
`Onboarding/OnboardingFlow.cs` (readiness predicate),
`Onboarding/GuideNarrations.cs`, `FakeScriptLoader.cs` (demo script).

## Two separate first-run checks (don't conflate them)

| Check | File watched | Effect when missing |
|---|---|---|
| `IsFirstRun()` (MainWindow) | `%APPDATA%\CloudJump\settings.json` | Onboarding dialog shown with `firstRun: true` (auto-start eligible) |
| Sidecar load (MainWindow) | `%LOCALAPPDATA%\CloudJump\provider_sidecar.json` | Provider type defaults to `"fake"` (offline demo) |

The sidecar file only drives the fake-provider default — it does **not**
trigger onboarding.

## The click sequence (the only clicks a first-run user makes)

### 1. Launch
Run `CloudJump.App.exe`. The main window opens; because `IsFirstRun()` is
true, the **"Welcome to CloudJump"** dialog appears automatically. No Run
click is needed to reach it.

### 2. Step 1 — "What CloudJump does"
What's shown: privacy blurb (everything local by default) +
"Sessions start in DryRun: the agent plans and narrates every step but sends
no input until you opt in."
Buttons: **Back** (disabled on step 1) · **Next** · **Skip for now**.
→ click **Next**. Screens do **not** auto-advance.

### 3. Step 2 — "Pick a planner"
Three text fields, all pre-filled, **no input needed** on a fresh install:

- Planner endpoint: `http://192.168.5.70:8096/v1` (default; the fields keep
  their defaults and remain visible even for the fake provider)
- Planner model: `Qwen4-35B-A3B` (default)
- Provider type: `fake` (pre-filled because the sidecar file was missing)

→ click **Next**.

### 4. Step 3 — "Privacy & your first dry-run"
What's shown: capture-exclusions primer (terminals always excluded; manage in
Settings → Capture Exclusions) + the notice that on Finish the console gets
the sample task "Open Notepad and type Hello".
The Next button is now labeled **Finish** (Back is enabled).
→ click **Finish**.

There is no capture-permission prompt and no "Allow" click — step 3 is
informational text only. **Skip for now** (available at any step) closes the
dialog without persisting and without auto-start; the main window appears,
and onboarding will re-show on the next launch (since `IsFirstRun()` remains
true — no `settings.json` was written).

### 5. After Finish — zero further clicks
On the main window, automatically, in this order:

1. Settings persist through the normal settings path. For `fake`, only the
   sidecar (`provider_sidecar.json`) is written; Core `settings.json` is
   intentionally **not** touched (the fake provider needs no endpoint/model).
2. The task input is seeded with "Open Notepad and type Hello".
3. Status line: "Onboarding complete — press Run to try the sample dry-run
   task." (informational — the next step happens by itself)
4. The Settings expander opens.
5. ~100 ms later the app **auto-starts** the dry-run session:
   `DryRunReadiness.Ready("fake", …, task, DryRun)` is true, so
   `OnRunClicked` fires programmatically. The user does **not** click Run.

### 6. The dry-run session completes on its own
The fake provider replays the built-in 3-step demo script
(`FakeScriptLoader.BuiltInDemoScript()`); every step is **recorded only**
(DryRun sends no input to apps):

| Turn | Tool | Arguments |
|---|---|---|
| 1 | `open` | `{"target": "notepad"}` |
| 2 | `type` | `{"element": "#0", "text": "Hello"}` |
| 3 | `done` | `{"summary": "Opened Notepad and typed Hello", "success": true}` |

When the `done` call lands, the session finishes by itself — there is **no
"Done" button** to click. Afterwards: Run is re-enabled, Stop is disabled,
and the step timeline shows the recorded turns.

## End state after the first run

- **Mode: DryRun** — `ModeSettings.DefaultMode` is `SessionMode.DryRun`;
  Guide mode is entered only by explicit user selection in Settings, it is
  *not* the post-onboarding default.
- **Provider: `fake`**; the endpoint/model fields keep their defaults and
  stay visible (change to `openai-compatible` any time in Settings).
- **Task input** still holds the sample task — edit it and press Run any
  time to start another session.

## Subsequent launches (known behavior)

On the fake-provider path, Core `settings.json` was never written, so
`IsFirstRun()` is still true and onboarding **repeats** on the next launch
(auto-start repeats too). Onboarding stops appearing once a non-fake
provider configuration is saved (which writes `settings.json`).

## VM verification checklist

- [ ] Fresh profile: no `%APPDATA%\CloudJump`, no `%LOCALAPPDATA%\CloudJump`
- [ ] Launch → "Welcome to CloudJump" dialog appears automatically
- [ ] Step 1 "What CloudJump does" → click **Next** (Back disabled, "Skip for now" present)
- [ ] Step 2 "Pick a planner": provider pre-filled `fake`, endpoint/model at defaults → click **Next**
- [ ] Step 3 "Privacy & your first dry-run": button reads **Finish** → click **Finish**
- [ ] No further clicks: task auto-seeded, session auto-starts ~100 ms later
- [ ] Step timeline records `open` → `type` → `done`; session completes on its own
- [ ] No error dialogs, no capture-permission prompt, no dead-end button
- [ ] Mode stays DryRun; endpoint/model defaults unchanged

## Technical reference

- **Readiness predicate** — `DryRunReadiness.Ready(provider, endpoint,
  model, taskText, mode)` in `src/CloudJump.App/Onboarding/OnboardingFlow.cs`:
  `fake` → ready iff task text non-empty and mode is DryRun/Guide;
  `openai-compatible` → additionally requires a valid http(s) endpoint and a
  non-empty model. Background/Drive modes are never "ready" for a dry-run.
- **Demo script** — `FakeScriptLoader.BuiltInDemoScript()` is used when the
  `CJ_DEV_FAKE_SCRIPT` env-var script is absent; tool names/args follow the
  `PlannerTools` schemas (`open` takes a single `target`).

## Regression tests

`tests/CloudJump.App.Tests/OnboardingFlowTests.cs` covers:

- `DryRunReadiness.Ready()` (fake: mode/task gating; openai-compatible:
  endpoint+model requirements; Background/Drive rejected)
- `OnboardingStepNames.GetTitle()` (the three dialog titles + unknown → "?")
- `GuideNarrations.For()` (per-action narrations + unknown-action fallback)
- `FakeScriptLoader.BuiltInDemoScript()` (3 steps open/type/done, step 1 args
  exactly `{"target": "notepad"}`)
