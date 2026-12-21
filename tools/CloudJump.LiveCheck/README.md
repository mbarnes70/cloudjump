# CloudJump.LiveCheck — Phase-2 live verification harness

Drives real Windows apps end-to-end through the REAL composition
(`RealUIAutomationAdapter` -> `SafetyService` -> gated `InputService`, and
`UiaTreeExporter` -> `PlannerSession` with a scripted planner client ->
`InputPlanExecutor`): launches its OWN target app, types ONE fixed benign
line, reads it back via UIA, then kills only the instance it launched. This
is the Phase-2 exit-criterion harness (background-mode live run, kill-switch,
drive-mode takeover, Settings-app e2e); P2-25 covers the headless
drive-pacing/takeover unit tests, this covers the LIVE run.

## Scenarios

| Flag | What it proves |
|---|---|
| *(none)* / `-Background` | Notepad background e2e: launch own notepad, scripted-planner session types `CheckText` into the Edit control, UIA readback MATCH |
| `-DryRun` | Composition mechanics + real-adapter seam; no launch, no hooks, no input |
| `-KillSwitch` | Drive mode with opt-in; Esc×2 injected through the real drive path trips `StopReason.KillSwitch`; post-stop actions are vetoed by the gate |
| `-Takeover` | Slow paced drive burst (150 ms/char); an untagged user key injection mid-burst trips `StopReason.Takeover`; the in-flight burst completes normally; `ElapsedPacingMs` proves real paced SendInput |
| `-Settings` | Settings-app background e2e: launch own `SystemSettings` via `ms-settings:`, wait out the DWM cloak race, `SetValue` (ValuePattern) into the search box, re-walk the tree, readback MATCH |

Only ONE scenario runs per invocation. Usage errors exit `2`.

## Files

| File | Role |
|---|---|
| `Program.cs` | Entry point, scenario dispatch, launch/readback/cleanup for all scenarios |
| `LiveComposition.cs` | Real-adapter reflection bridge, tree-walk snapshot, scripted planner client, two-stage DryRun |
| `CloudJump.LiveCheck.csproj` | `net10.0-windows10.0.19041.0`, x64, refs Uia/Brain/Input/Safety (read-only) |

Registered in `CloudJump.slnx` (the solution lists tools). No frozen project
(`CloudJump.Uia`, `CloudJump.Brain`, `CloudJump.Input`, `CloudJump.Safety`)
was modified.

## Build

```
dotnet build tools/CloudJump.LiveCheck/CloudJump.LiveCheck.csproj -c Release
```

## DryRun (safe — no launch, no hooks, no input)

```
tools\CloudJump.LiveCheck\bin\Release\net10.0-windows10.0.19041.0\CloudJump.LiveCheck.exe -DryRun
```

Two stages, nothing is dispatched and no app is launched:

- **Stage 1** — composition mechanics against the public `FakeUIAutomationAdapter`:
  gate policy (`Decide()` vetoes in DryRun mode, allows in Background, vetoes
  Drive-mode requests), `SafetyService` + `InputService` + `InputPlanExecutor` +
  `PlannerSession` construction, scripted plan shape (turn 1 = `type` into the
  Edit element with the fixed text, turn 2 = `done`).
- **Stage 2** — the REAL adapter bridge (`CreateRealAdapter`).

Exit codes: `0` both stages pass · `3` stage 1 passes but the real adapter seam
is BLOCKED · `1` stage 1 failed · `2` usage.

## Live runs (ORCHESTRATOR only — these drive a real machine)

```
tools\CloudJump.LiveCheck\bin\Release\net10.0-windows10.0.19041.0\CloudJump.LiveCheck.exe [-Background | -KillSwitch | -Takeover | -Settings]
```

Preconditions: the machine must be UNLOCKED and at the interactive desktop
(raw-input hooks, `SendInput`, and UIA all require an interactive session).
The harness runs best from a scheduled task in the user's interactive session
(a plain SSH/WinRM session has no desktop to drive).

### Pass evidence (never exit codes alone)

Each scenario must print observable runtime artifacts:

- `-Background`: `export: N elements` tree, `session: Completed`, `readback: … MATCH`.
- `-KillSwitch`: `reason=KillSwitch` from the safety stop event, then the gate
  printing `allowed=False` / `execute ok=False` for a post-stop request.
- `-Takeover`: `reason=Takeover` mid-burst, burst result `ok=True` with
  `ElapsedPacingMs` > 0 (positive proof of real paced SendInput), readback
  contains the burst text.
- `-Settings`: `focus path=Pattern`, `type path=Pattern`, `readback … MATCH`.

All scenarios end with `[LiveCheck] RESULT: PASS` (exit `0`) or
`[LiveCheck] RESULT: FAIL` (exit `1`).

### Settings scenario notes (the DWM cloak race)

A freshly launched UWP Settings window can come up `DWM_CLOAKED_INAPP`
(`cloaked=2`): foreground and "visible" but rendering nothing, with an empty
UIA tree (`rootKids=0`) and zero bounds — `SetValue` then fails with
"element has no bounds". The scenario therefore:

1. kills stale `SystemSettings` instances and waits until NONE remain before
   launching (the shell routes `ms-settings:` activation to existing
   instances; a dying instance can swallow the activation);
2. launches via the `ms-settings:` shell protocol (the proven path;
   `IApplicationActivationManager.ActivateApplication` was tried and
   REJECTED — it leaves the window cloaked);
3. polls `DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED=14)` for up to 10 s,
   escalating to minimize+restore, and fails fast for retry if still cloaked;
4. only accepts a search-box Edit with non-empty bounds;
5. retries the whole scenario up to 3 times (each attempt is self-contained).

`-Settings` kills pre-existing `SystemSettings` instances by design (D8) —
same scoped exception as `KillStaleNotepads()` for the Notepad scenarios.

## Cleanup guarantee

`Cleanup` runs in a `finally` block on every exit path: releases any held
input, stops the kill-switch hooks, disposes safety, then kills ONLY the
target-app PIDs this tool launched. Unsaved text is discarded on purpose (no
save dialog): the only content is the fixed check line. No other process,
window, or document is ever touched.

## Safety invariants (hard)

- Targets ONLY processes the tool launched (Notepad scenarios snapshot-and-
  exclude pre-existing PIDs; `-Settings` kills stale instances by design per
  D8, then kills only its own `launchedPid`).
- The ONLY typeable text is `Program.CheckText` ("CloudJump LiveCheck OK") —
  a compile-time constant, not overridable by CLI, env, or task spec. The
  scripted planner emits only that text (the `-Takeover` burst text is a
  second compile-time constant).
- Readback reads only the launched window's element tree.
- Kill-switch hooks (`Win32RawInputMonitor`) are installed before any input and
  fail-closed: if hooking fails, the run aborts (`HookFailure`).
- Background mode never performs fallback clicks (`RealUIAPatternDriver`
  returns `Point.Empty` for centers by design), so all background interaction
  is UIA pattern-based against the launched window only.

## History note — the old "KNOWN BLOCKER" is RESOLVED

An earlier revision of this README documented the real UIA adapter as
unconstructable on .NET 10 (`Assembly.Load("UIAutomationClient")` failure,
`CUIAutomation` without IDispatch, wrong call shapes). That defect was fixed
in commit `5445112` ("fix(uia,input): repair the real input path for Win11
UIA"): the adapter now uses `Interop.UIAutomationClient` with
`UIA_ControlTypeIds` and typed COM calls. Live runs against the real adapter
pass on this host (see `docs/DECISIONS-2026-12-21.md`, D13).