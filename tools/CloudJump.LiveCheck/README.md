# CloudJump.LiveCheck — Phase-2 live verification harness

Drives ONE real app (Notepad) end-to-end through the REAL composition
(`UiaTreeExporter` -> `PlannerSession` with a scripted planner client ->
`InputPlanExecutor` -> gated `InputService`, Background mode): launches its own
`notepad.exe`, types ONE fixed benign line, reads it back via UIA, then kills
only the instance it launched. This is the Phase-2 exit-criterion harness
(background-mode live run in a real app); P2-25 covers the headless
drive-pacing/takeover tests, this covers the LIVE run.

## Files

| File | Role |
|---|---|
| `Program.cs` | Entry point, Notepad launch/readback/cleanup, live run |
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
is BLOCKED (current known state — see below) · `1` stage 1 failed · `2` usage.

## Live run (ORCHESTRATOR only — this drives a real machine)

```
tools\CloudJump.LiveCheck\bin\Release\net10.0-windows10.0.19041.0\CloudJump.LiveCheck.exe
```

Preconditions: the machine must be unlocked (Background mode injects input; a
locked desktop cannot receive it), and the Stage-2 blocker below must be fixed
(or the live run will exit 1 with the adapter diagnostic).

### What "pass" looks like

Exit code `0` and, in order:

1. `[LiveCheck] launch: pid=… hwnd=…` — the tool's OWN new notepad instance.
2. `[LiveCheck] export: N elements` + the full UIA tree text (includes an
   `Edit` node for the Notepad text area).
3. `[LiveCheck] session: Completed, 2 turn(s)` with per-turn timing lines.
4. `[LiveCheck] readback: value='CloudJump LiveCheck OK' … -> MATCH` — the
   typed line read back from the live Notepad via UIA `Value` pattern.
5. `[LiveCheck] cleanup: killed pid … (launched by this tool)`.
6. `[LiveCheck] RESULT: PASS`.

A replay log (`%TEMP%\CloudJump.LiveCheck\session_*.jsonl`) is written either
way — it is the audit trail of the session.

### Cleanup guarantee

`Cleanup` runs in a `finally` block on every exit path: releases any held
input, stops the kill-switch hooks, disposes safety, then kills ONLY the
notepad PIDs this tool launched (the pid it found + the stub it started, deduped,
both captured before launch). Unsaved text is discarded on purpose (no save
dialog): the only content is the fixed check line. No other process, window, or
document is ever touched.

## Safety invariants (hard)

- Targets ONLY a `notepad.exe` process the tool launched: PIDs present before
  launch are snapshotted and excluded; the window handle is only taken from a
  notepad PID in the "new" set. Never Settings, Explorer, or anything else.
- The ONLY typeable text is `Program.CheckText` ("CloudJump LiveCheck OK") —
  a compile-time constant, not overridable by CLI, env, or task spec. The
  scripted planner emits only that text.
- Readback reads only the Notepad element tree of the launched window.
- Kill-switch hooks (`Win32RawInputMonitor`) are installed before any input and
  fail-closed: if hooking fails, the run aborts.
- Background mode never performs fallback clicks (`RealUIAPatternDriver`
  returns `Point.Empty` for centers by design), so all interaction is UIA
  pattern-based against the launched window only.

## Known blocker — live run currently impossible (frozen-project defect)

Stage 2 of DryRun reports `BLOCKED` (exit 3). The REAL adapter cannot be
constructed on this machine, and this is NOT fixable from the harness side:

1. `CloudJump.Uia.RealUIAutomationAdapter`'s constructor does
   `Assembly.Load("UIAutomationClient")` + `new CUIAutomation()`. On .NET 10
   that assembly is not found: `FileNotFoundException` (verified via
   `-DryRun`; the exception is surfaced unwrapped by the harness).
2. .NET's default `AssemblyLoadContext` does not probe the legacy .NET
   Framework GAC, and the GAC copy of `UIAutomationClient.dll`
   (`C:\Windows\Microsoft.NET\assembly\GAC_MSIL\…`) is the WRONG assembly —
   it is the `System.Windows.Automation` managed client library, not the COM
   interop PIA containing `UIAutomationClient.CUIAutomation`.
3. No interop assembly named `UIAutomationClient` exists anywhere on the
   machine, and `tlbimp.exe` is not installed, so a `COMReference` interop
   cannot be generated here either.
4. Even with an interop, the adapter's `dynamic` late-bound design only works
   if the COM object supports IDispatch — verified probe: the registered
   `CUIAutomation` coclasses (`{FF48DBA4-60EF-4201-AA87-54103EEF594E}` and
   the UIA8 one) do NOT (RuntimeBinderException on `get_DesktopElement`).
5. Additionally, the adapter's element call shapes
   (`GetPropertyValue(new[] { 30090 })` etc.) do not match the real UIA COM
   signatures (`int propertyId`), so they would not bind even against a
   correct interop.

**What the fix requires (CloudJump.Uia owner):** a working UIA binding on
.NET 10 — either a shipped/tlbimp-generated interop assembly referenced as
`COMReference` (with call shapes corrected to the real UIA signatures), or a
rewrite against a supported UIA API — plus a public factory seam
(e.g. `UiaExporter.CreateRealAdapter()`) so consumers stop reflecting into
the internal type. Until then the live run exits 1 with the adapter
diagnostic; DryRun Stage 1 still proves the rest of the composition.