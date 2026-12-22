# CloudJump — Delegated Decision Log (2026-12-21 night)

Window: 2026-12-21 night (Eastern), spike-then-decide task for P6-5 scroll/drag/open gap resolution.

Authority: Kanban task t_5ed43040 (assignee freellmapi-2), frozen-project rule mandate.
Decision numbering is per-file; D1 here is distinct from D1–D14 in DECISIONS-2026-12-21.md.

---

## D1 — P6-5: Scroll, Drag, and Open actions formally descoped from v1

**Finding:** DESIGN.md §3 goal 3 lists the agent action set as "click, type, press keys, scroll, drag, open apps/files/URLs". `InputPlanExecutor.cs` (frozen, `src/CloudJump.Brain/Planner/`) implements click/type/press/wait/inspect/done; the cases for `scroll`, `drag`, `open` throw:

```
tool '{toolName}' has no gated input path (no coordinate fallback exists); step failed
```

No coordinate-based input primitives exist anywhere in the frozen projects today (verified: no `MOUSEEVENTF_WHEEL` / `SendInput` wheel / drag code outside tests; `InputActionKind` enum lacks Scroll/Drag/Open; `IInputSink` has no wheel or drag methods; `RealInputSink` has no wheel or drag implementation).

**Decision:** Descope all three actions (`scroll`, `drag`, `open`) from v1 scope. The gap is acknowledged in DESIGN.md but cannot be resolved without violating the frozen-project rule. v1 ships with the explicit failure mode; v2 can revisit when a coordinate-input path is designed and the frozen projects are unfrozen.

**Rationale:**

1. **Scroll** — Requires mouse wheel injection (`MOUSEEVENTF_WHEEL` via `SendInput`). The entire gated input stack (`IInputSink` → `RealInputSink` → `InputService` → `InputActionKind`) has zero wheel support. Adding it requires new enum values, new interface methods, new sink implementation, and new service dispatch — all in frozen `CloudJump.Input`.

2. **Drag** — Requires coordinate mouse move + button down/up sequences. Same stack has no drag primitives. Adding it requires the same frozen-project surface changes as scroll plus multi-step coordinate choreography.

3. **Open** — Could theoretically launch apps/files/URLs via `Process.Start` / `ShellExecute` in non-frozen `CloudJump.App`. However:
   - The real executor path (`InputPlanExecutor`) is frozen and throws before any App-side code can intercept.
   - The App currently uses `RecordingDryRunExecutor` (dry-run only); no real-execution consumer exists.
   - An App-side wrapper executor intercepting "open" would be dead code with no live consumer in v1.
   - Keeping the action set consistent (all three behind the same gate) means if scroll/drag are descoped, open should be too.

**Consequences:**

- **DESIGN.md §3 goal 3** is aspirational for v1; the delivered action set is click, type, press keys, wait, inspect, done.
- The executor throws `PlanExecutionException` with the current internal-sounding message for scroll/drag/open.
- **Finding (not a fix):** The error message lives in frozen `InputPlanExecutor.cs:166-167` and cannot be improved without violating the frozen-project rule. v2 should replace it with a user-friendly "not supported in v1" message when the executor is unfrozen.
- No code changes in this decision. Full test suite must remain green.

**Evidence:**

- `src/CloudJump.Brain/Planner/InputPlanExecutor.cs:162-168` — scroll/drag/open throw
- `src/CloudJump.Input/InputTypes.cs:17-27` — InputActionKind enum (no Scroll/Drag/Open)
- `src/CloudJump.Input/IInputSink.cs` — interface (no wheel/drag methods)
- `src/CloudJump.Input/RealInputSink.cs` — implementation (no wheel/drag)
- `src/CloudJump.Input/InputService.cs` — service dispatch (no wheel/drag)
- `tests/CloudJump.Brain.Tests/Planner/InputPlanExecutorTests.cs:200-211` — existing test `UnsupportedTool_FailsStep_NeverFallsBackToCoordinates` asserts the exception is thrown

**Verification:** Run full solution build and test suite; all must pass.
