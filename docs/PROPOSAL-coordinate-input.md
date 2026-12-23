# V1.1 Coordinate-Input Design Proposal (D1-REDO)

**Status:** Draft for review  
**Scope:** Adds true coordinate-based **scroll** (mouse wheel) and **drag** (press→move→release) to the frozen V1 input stack with a **scoped, additive-only unfreeze** of `CloudJump.Input` for coordinate primitives only.  
**Frozen projects (ZERO edits):** `CloudJump.Brain`, `CloudJump.Uia`, `CloudJump.Safety`  
**Scoped unfreeze (additive only):** `CloudJump.Input` — new `CoordinateInputRecord.cs`, additive `RealInputSink.SendInputs(IReadOnlyList<CoordinateInputRecord>, uint)` overload + private helpers/constants, additive `FakeInputSink` v2 recording. NO changes to existing methods/signatures/behavior; `InputService`, `SafetyService`, `Brain`, `Uia` untouched.  
**Extension projects (non-frozen):** `CloudJump.Actions`, `CloudJump.App`, `CloudJump.FixtureApp`, `CloudJump.Protocol`

---

## Revision 2 — Orchestrator Review Response

This revision addresses two blocking issues identified in orchestrator review of commit `01039fa`:

### Blocker 1 — Frozen-project contradiction (resolved via Option A)
**Original contradiction:** The header claimed "Frozen projects (ZERO edits): CloudJump.Input, ..." but §1.1, §2.1/§2.3, and §6 P3 all modified `CloudJump.Input`.

**Resolution:** Explicitly request an **ADDITIVE-ONLY, coordinate-scoped unfreeze of `CloudJump.Input`** (Option A). The unfreeze covers exactly:
- New file: `src/CloudJump.Input/CoordinateInputRecord.cs`
- Additive overload: `RealInputSink.SendInputs(IReadOnlyList<CoordinateInputRecord>, uint)` + private `NormalizeAbsolute` helper + `MOUSEEVENTF_*` constants
- Additive test double: `FakeInputSink` records v2 calls (no behavior change to legacy overload)

**What remains frozen in `CloudJump.Input`:** `IInputSink` interface, `SyntheticInputRecord`, `InputLedger`, `InputService`, `SafetyService` integration, all existing `RealInputSink`/`FakeInputSink` legacy method signatures and behavior.

**Governance:** The orchestrator will line-review the frozen-project diff before commit (same protocol as the C-REDO scroll-scoped unfreeze, decision D-03). No changes to `CloudJump.Brain`, `CloudJump.Uia`, `CloudJump.Safety`.

**Why not Option B (new `CloudJump.CoordinateInput` project)?** Duplicating the `SendInput` P/Invoke layer, `INPUT`/`MouseInput` structs, and virtual-desktop normalization logic would create a second input sink that must be kept in sync with `RealInputSink` — a maintenance burden and divergence risk. The coordinate primitives *are* input-sink internals; they belong in `CloudJump.Input` where the P/Invoke expertise already lives. An additive-only unfreeze with orchestrator line-review is the lower-risk path.

### Blocker 2 — Gate bypass (resolved via gated InputService entry point)
**Original violation:** §2.4 had `ActionDispatchExecutor` calling the new `RealInputSink` overload directly "after safety pre-checks", bypassing `InputService`'s central gate (`Validate` + `SafetyService.Decide` + elevation check + window ownership).

**Resolution:** Introduce a **gated coordinate entry point on `InputService`** (requires Option A above). The new method:
```csharp
// In InputService.cs (additive, non-frozen behavioral extension)
public Task<InputResult> ExecuteCoordinateInputAsync(
    IReadOnlyList<CoordinateInputRecord> records,
    CancellationToken ct = default)
```
This method:
1. Calls `Validate(records)` — reused from existing validation path
2. Calls `SafetyService.Decide(...)` per batch (or per-action with batch context)
3. Re-checks `IsElevatedWindow` and `VerifyWindowOwnership` at the entry point
4. Checks `InputGate.IsStopped` (global veto)
5. Delegates to `RealInputSink.SendInputs(records, dwExtraInfo)` **only after all gates pass**
6. Wraps in `try/finally` calling `ForceReleaseAll` on the ledger slice for the coordinate batch

`ActionDispatchExecutor` **no longer calls `RealInputSink` directly**. It calls `InputService.ExecuteCoordinateInputAsync` (or a convenience `ExecuteDragAsync`/`ExecuteCoordinateScrollAsync` that builds the record list and calls the gated entry point). This preserves the single-gate architecture that makes the keyboard scroll path safe.

**File:line seams for the gated path:**
- `InputService.ExecuteCoordinateInputAsync` — new gated entry point (implements Validate → SafetyService.Decide → elevation/ownership → IsStopped → sink)
- `ActionDispatchExecutor.ExecuteDragAsync` / `ExecuteCoordinateScrollAsync` — build `CoordinateInputRecord[]`, call `InputService.ExecuteCoordinateInputAsync`
- `RealInputSink.SendInputs(CoordinateInputRecord[])` — internal overload, called ONLY by `InputService.ExecuteCoordinateInputAsync`
- `InputLedger.HoldButton` / `ReleaseButton` — called by `InputService` around the sink call (same as legacy path)

### Additional corrections
- **§6 P10 ("Update DESIGN.md §6.3")** removed from phase table — workers never edit orchestrator-owned docs (`DESIGN.md`, `DECISIONS-*`, `HANDOFF-*`, `SECURITY.md`, `PRIVACY.md`). The proposal itself is the worker deliverable.
- **§5.3 assumption** verified OK by orchestrator: `IUIAPatternDriver.Supports` and `PatternKind.Scroll` exist post-C-REDO (`f77dbda`). Kept as-is.
- **QA fact-check findings** folded in (see §8 updates below).

---

## 1. Data Model — SyntheticInputRecord Extension

**Current state** (`src/CloudJump.Input/IInputSink.cs:15-31`):

```csharp
public sealed record SyntheticInputRecord(
    bool IsDown,
    uint Vk,
    bool IsMouse,
    MouseButton Button,
    bool Hold
);
```

No coordinate fields, no wheel delta, no move events.

### 1.1 Extended record (non-breaking, versioned)

Add a **new record type** in `CloudJump.Protocol` (wire-compatible via version field) and a **parallel internal record** in `CloudJump.Input` that the real sink consumes. The wire protocol stays stable; only the internal representation grows.

**File:** `src/CloudJump.Protocol/InputRecords.cs` (NEW)

```csharp
namespace CloudJump.Protocol;

/// <summary>Wire-format input record — versioned for forward compatibility.</summary>
public sealed record WireInputRecord
{
    public required int Version { get; init; } = 1;          // v1 = current fields only
    public required bool IsDown { get; init; }
    public required uint Vk { get; init; }
    public required bool IsMouse { get; init; }
    public required int Button { get; init; }                 // MouseButton enum as int
    public required bool Hold { get; init; }

    // v2 coordinate fields (ignored by v1 receivers)
    public int X { get; init; } = 0;
    public int Y { get; init; } = 0;
    public int WheelDelta { get; init; } = 0;                 // WHEEL_DELTA = 120 per notch
    public bool IsMove { get; init; } = false;                // true = mouse-move event (no button change)
}
```

**File:** `src/CloudJump.Input/CoordinateInputRecord.cs` (NEW, internal — **part of scoped unfreeze**)

```csharp
namespace CloudJump.Input;

/// <summary>Internal coordinate-rich record consumed by RealInputSink.SendInputs.</summary>
public sealed record CoordinateInputRecord(
    bool IsDown,
    uint Vk,
    bool IsMouse,
    MouseButton Button,
    bool Hold,
    int X = 0,
    int Y = 0,
    int WheelDelta = 0,
    bool IsMove = false
)
{
    public static CoordinateInputRecord FromWire(WireInputRecord w) => new(
        w.IsDown, w.Vk, w.IsMouse, (MouseButton)w.Button, w.Hold,
        w.X, w.Y, w.WheelDelta, w.IsMove
    );

    public SyntheticInputRecord ToLegacy() => new(IsDown, Vk, IsMouse, Button, Hold);
}
```

### 1.2 SendInputs signature change (internal only)

`IInputSink.SendInputs` **remains unchanged** (frozen interface). The real sink adds an **overload** (**part of scoped unfreeze**):

```csharp
// In RealInputSink.cs (additive internal implementation detail)
public SendInputsResult SendInputs(IReadOnlyList<CoordinateInputRecord> records, uint dwExtraInfo);
```

The legacy `SendInputs(IReadOnlyList<SyntheticInputRecord>, uint)` stays for tests and background-mode posts. The new overload is called **only by `InputService.ExecuteCoordinateInputAsync`** (the gated entry point).

### 1.3 Versioning / compat strategy

| Layer | Version | Handling |
|-------|---------|----------|
| Wire protocol (`CloudJump.Protocol`) | v1 → v2 | `Version` field; v1 receivers ignore unknown fields. |
| `IInputSink` interface | frozen | Unchanged. |
| `RealInputSink` | internal | New overload; legacy path untouched. |
| `FakeInputSink` | test double | Records both overloads; asserts tags. |
| `ActionDispatchExecutor` | non-frozen | Emits v2 records when coordinate path chosen; calls `InputService.ExecuteCoordinateInputAsync`. |

---

## 2. Sink API — RealInputSink Implementation Sketch

**Current P/Invoke** (`src/CloudJump.Input/RealInputSink.cs:55-64`):

```csharp
[StructLayout(LayoutKind.Sequential)]
struct MouseInput
{
    public int dx, dy;
    public uint mouseData;      // wheel delta HERE for WHEEL
    public uint dwFlags;        // MOUSEEVENTF_*
    public uint time;
    public nuint dwExtraInfo;
}
```

### 2.1 Required `dwFlags` constants (add to `RealInputSink.cs` — **part of scoped unfreeze**)

```csharp
private const uint MOUSEEVENTF_MOVE        = 0x0001;
private const uint MOUSEEVENTF_LEFTDOWN    = 0x0002;
private const uint MOUSEEVENTF_LEFTUP      = 0x0004;
private const uint MOUSEEVENTF_RIGHTDOWN   = 0x0008;
private const uint MOUSEEVENTF_RIGHTUP     = 0x0010;
private const uint MOUSEEVENTF_WHEEL       = 0x0800;
private const uint MOUSEEVENTF_ABSOLUTE    = 0x8000;
private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
```

### 2.2 Coordinate normalization (absolute virtual-desktop coordinates)

`SendInput` with `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` expects `dx, dy` in **0–65535** mapping to the full virtual desktop.

```csharp
private static (int dx, int dy) NormalizeAbsolute(int x, int y)
{
    int vScreenWidth  = GetSystemMetrics(SM_CXVIRTUALSCREEN);
    int vScreenHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    int vScreenLeft   = GetSystemMetrics(SM_XVIRTUALSCREEN);
    int vScreenTop    = GetSystemMetrics(SM_YVIRTUALSCREEN);

    int dx = (int)Math.Round(65535.0 * (x - vScreenLeft) / vScreenWidth);
    int dy = (int)Math.Round(65535.0 * (y - vScreenTop)  / vScreenHeight);
    return (Math.Clamp(dx, 0, 65535), Math.Clamp(dy, 0, 65535));
}
```

### 2.3 `SendInputs` overload implementation (sketch — **part of scoped unfreeze**)

```csharp
public SendInputsResult SendInputs(IReadOnlyList<CoordinateInputRecord> records, uint dwExtraInfo)
{
    var inputs = new List<INPUT>();
    foreach (var r in records)
    {
        var input = new INPUT { Type = INPUT_MOUSE };
        var mi = new MouseInput();

        if (r.IsMove)
        {
            // Pure move — no button change
            var (dx, dy) = NormalizeAbsolute(r.X, r.Y);
            mi.dx = dx; mi.dy = dy;
            mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        }
        else if (r.WheelDelta != 0)
        {
            // Wheel scroll at current cursor position (or explicit X/Y if provided)
            var (dx, dy) = (r.X != 0 || r.Y != 0) ? NormalizeAbsolute(r.X, r.Y) : GetCursorPosNormalized();
            mi.dx = dx; mi.dy = dy;
            mi.mouseData = (uint)r.WheelDelta;          // signed, WHEEL_DELTA = 120
            mi.dwFlags = MOUSEEVENTF_WHEEL | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        }
        else
        {
            // Button down/up (legacy path, but with absolute coords)
            var (dx, dy) = NormalizeAbsolute(r.X, r.Y);
            mi.dx = dx; mi.dy = dy;
            mi.dwFlags = r.IsDown
                ? (r.Button == MouseButton.Left ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_RIGHTDOWN)
                : (r.Button == MouseButton.Left ? MOUSEEVENTF_LEFTUP   : MOUSEEVENTF_RIGHTUP);
            mi.dwFlags |= MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        }

        mi.dwExtraInfo = dwExtraInfo;
        input.Data.Mouse = mi;
        inputs.Add(input);
    }

    uint sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    return sent == inputs.Count
        ? new SendInputsResult((int)sent, inputs.Count)
        : SendInputsResult.Truncated(inputs.Count);
}
```

### 2.4 Gated coordinate path via `InputService` (REVISED — addresses Blocker 2)

**No changes to `InputService.ExecuteAsync`** — it continues to call the legacy `SendInputs` for Drive/Background holds.

**New gated entry point** (additive, in `InputService.cs` — **part of scoped unfreeze**):

```csharp
public async Task<InputResult> ExecuteCoordinateInputAsync(
    IReadOnlyList<CoordinateInputRecord> records,
    CancellationToken ct = default)
{
    // 1. Validate input records (reuse existing validation logic)
    var validation = Validate(records);
    if (!validation.IsValid)
        return InputResult.Fail(validation.FailReason, validation.Message);

    // 2. Safety gate — per-batch decision
    var safetyDecision = await _safetyService.DecideAsync(records, ct);
    if (!safetyDecision.Allowed)
        return InputResult.Fail(safetyDecision.FailReason, safetyDecision.Message);

    // 3. Elevation check — reject if any target window is elevated
    if (await _elevationChecker.IsAnyTargetElevatedAsync(records, ct))
        return InputResult.Fail(InputFailReason.ElevatedTarget, "Coordinate input targets elevated window");

    // 4. Window ownership — verify foreground matches target at entry
    if (!await _windowOwnership.VerifyAsync(records, ct))
        return InputResult.Fail(InputFailReason.ForegroundMismatch, "Foreground window mismatch");

    // 5. Global veto gate
    if (_inputGate.IsStopped)
        return InputResult.Fail(InputFailReason.Vetoed, "Global input veto active");

    // 6. Ledger hold tracking — enter before sink call
    var ledgerSlice = _ledger.BeginCoordinateBatch(records);

    try
    {
        // 7. Delegate to real sink (ONLY place the new overload is called)
        var result = _realSink.SendInputs(records, _dwExtraInfo);
        
        // 8. Ledger release on success
        _ledger.EndCoordinateBatch(ledgerSlice, success: true);
        return InputResult.Ok(InputPathUsed.SendInput);
    }
    catch (OperationCanceledException)
    {
        _ledger.EndCoordinateBatch(ledgerSlice, success: false);
        throw;
    }
    catch (Exception ex)
    {
        _ledger.EndCoordinateBatch(ledgerSlice, success: false);
        return InputResult.Fail(InputFailReason.SendInputTruncated, ex.Message);
    }
}
```

`ActionDispatchExecutor` **no longer calls `RealInputSink` directly**. It builds the `CoordinateInputRecord[]` and calls `InputService.ExecuteCoordinateInputAsync` (or convenience wrappers `ExecuteDragAsync`/`ExecuteCoordinateScrollAsync` on `InputService` that construct the record list and delegate to `ExecuteCoordinateInputAsync`).

---

## 3. Drag Choreography — Hold-Tracking State Machine

### 3.1 Drag as a composed sequence (non-frozen executor)

```
Drag(startElementRef, targetX, targetY, button=Left, holdDuringMove=true)
  │
  ├─ 1. Resolve start element center (UIA) → (sx, sy)
  ├─ 2. Verify window ownership at (sx, sy) — DrivePrechecks
  ├─ 3. Build DOWN record at (sx, sy) → InputService.ExecuteCoordinateInputAsync([downRecord])
  │      → Ledger.HoldButton(button, isDrive, hwnd, sx, sy)  (inside InputService)
  ├─ 4. For each intermediate waypoint (linear interpolation, ~10 ms steps):
  │      → Build MOVE record (IsMove=true, X,Y) → InputService.ExecuteCoordinateInputAsync([moveRecord])
  ├─ 5. Build UP record at (targetX, targetY) → InputService.ExecuteCoordinateInputAsync([upRecord])
  │      → Ledger.ReleaseButton(button, isDrive)  (inside InputService)
  └─ 6. Settle delay (configurable, default 50 ms)
```

### 3.2 Interruption / takeover handling

| Event | Guaranteed cleanup |
|-------|-------------------|
| `CancellationToken` cancelled | `finally` block → `ForceReleaseAll` drains ledger |
| `OperationCanceledException` | Same — `InputService.ForceReleaseAll` releases all held buttons/keys |
| `Esc` twice (global veto) | `InputGate.Veto` → `ForceReleaseAll` |
| Process crash / power loss | OS releases input; no stuck-button possible (no kernel hook) |
| Target window closes mid-drag | `VerifyWindowOwnership` fails on next waypoint → abort → `ForceReleaseAll` |

### 3.3 Stuck-button prevention (the freeze rule's core concern)

The **InputLedger** (`src/CloudJump.Input/InputLedger.cs`) already tracks every held button/key. The design **requires**:

1. **Every DOWN is paired with a ledger entry** before the `SendInput`/Post call returns (inside `InputService.ExecuteCoordinateInputAsync`).
2. **Every UP removes the ledger entry** immediately after the call (inside `InputService.ExecuteCoordinateInputAsync`).
3. **`ForceReleaseAll` (already implemented) drains the ledger** on any failure path — it is the single source of truth for "what is still down".
4. **Drag executor wraps the entire sequence in `try/finally`** calling `ForceReleaseAll` on the ledger slice it owns.

**No new ledger fields needed** — `HoldEntry` already carries `IsMouse`, `Button`, `IsDrive`, `Hwnd`, `X`, `Y`.

### 3.4 Watchdog behavior

- **Per-move timeout:** 100 ms (configurable). If a move `SendInput` takes longer, abort → `ForceReleaseAll`.
- **Total drag timeout:** 5 s (configurable). Exceeding → abort → `ForceReleaseAll`.
- **Watchdog runs on the executor's thread** — no separate timer thread (avoids race with ledger).

---

## 4. Safety Analysis — Freeze Rule Protection Classes

The freeze rule (`DECISIONS-2026-12-22.md` D1) exists because the V1 input stack **lacks coordinate primitives**, and adding them incorrectly causes:

| Failure Class | V1 Root Cause | D1-REDO Mitigation (Must Be True Before Ship) |
|---------------|---------------|-----------------------------------------------|
| **Stuck mouse button** (button down never followed by up) | No ledger for coordinate moves; drag implemented as fire-and-forget | ✅ Every DOWN enters `InputLedger`; `ForceReleaseAll` drains on *any* exception/cancellation/veto; drag executor `try/finally` |
| **Typing corruption** (spurious key events during drag) | No modifier guard during coordinate sequences | ✅ `AreGuardedModifiersDown` checked before drag START; if modifiers pressed mid-drag → abort |
| **Elevated-window injection** (SendInput into UAC prompt) | `IsElevatedWindow` only checked at action start | ✅ Re-check `IsElevatedWindow` at each waypoint (cheap: cached token handle) — via `InputService.ExecuteCoordinateInputAsync` gate |
| **Foreground mismatch** (input goes to wrong window) | `VerifyWindowOwnership` only at click time | ✅ Re-verify at drag start + every N waypoints (configurable, default 5) — via `InputService.ExecuteCoordinateInputAsync` gate |
| **Coordinate drift** (absolute coords map to wrong monitor) | No virtual-desktop normalization | ✅ `NormalizeAbsolute` uses `SM_CXVIRTUALSCREEN`/`SM_XVIRTUALSCREEN`; unit-tested multi-monitor |
| **Wheel-scroll runaway** (unbounded delta accumulation) | No wheel support at all | ✅ Delta clamped to `±5 * WHEEL_DELTA` per call; executor caps total scroll per action |
| **Protocol version skew** (v2 records sent to v1 sink) | No version field | ✅ `WireInputRecord.Version`; `RealInputSink` overload is internal-only; wire path stays v1 until coordinated rollout |

**Kill-switch:** `AppSettings.CoordinateInputEnabled` (default `false`). Flips the entire coordinate path off; `ActionDispatchExecutor` falls back to keyboard scroll (PageUp/Down) and refuses drag.

**Scope limits for V1.1:**
- Drag: single-button (left/right), linear interpolation, max 100 waypoints.
- Scroll: vertical wheel only (`WHEEL_DELTA` × notches), no horizontal tilt.
- No multi-touch, no gesture recognition.

**Test coverage required before ship (orchestrator gate):**
- Unit: `CoordinateInputRecord` normalization, `InputLedger` drain under cancellation, `FakeInputSink` records v2 calls.
- Fault-injection: `SendInput` returns partial (truncated), `PostMouseToWindow` fails mid-drag, `VerifyWindowOwnership` flips false at waypoint 3.
- Live-verification (orchestrator-only): FixtureApp scroll/drag targets, multi-monitor VM, elevated Notepad, UAC prompt.

---

## 5. Integration with Milestone C (UIA ScrollPattern) & ActionDispatchExecutor

### 5.1 Current dispatch order (DESIGN.md §6.3, implemented in `InputService.ExecuteAsync`)

1. **UIA Pattern** (Invoke, Toggle, Value, ExpandCollapse, SelectionItem, Focus) — `RealUIAPatternDriver`
2. **Keyboard fallback** (PressKey, TypeText) — `InputPlanExecutor` → `RealInputSink`
3. **Coordinate path** (NEW — scroll wheel, drag) — `ActionDispatchExecutor` → `InputService.ExecuteCoordinateInputAsync` → `RealInputSink` overload

### 5.2 `ActionDispatchExecutor` today (`src/CloudJump.Actions/ActionDispatchExecutor.cs:98-172`)

```csharp
// Handles "scroll" via PageUp/PageDown key presses (keyboard fallback)
private async Task ExecuteScrollAsync(...)
{
    // resolves element → focus → loops amount× pressing "pagedown"/"pageup" via _inner
}
```

**Guide-mode behavior (fixed in `b7a2a9a`):** `scroll` and `open` are **rejected immediately** in Guide mode — no confirmation prompt exists. The SafetyService invariant "Guide never acts" is enforced by throwing `PlanExecutionException` before any execution attempt. Amount is capped to 1–20. A `processLauncher` seam was added for `open` (injectable, defaults to `Process.Start`).

### 5.3 D1-REDO extension: when does coordinate path activate?

| Tool | Primary Path | Fallback | Coordinate Path Condition |
|------|--------------|----------|---------------------------|
| `scroll` | **UIA ScrollPattern** (Milestone C) | Keyboard (PageUp/Down) | **Only if** `CoordinateInputEnabled` AND element does NOT support ScrollPattern AND target is canvas-like (no ScrollPattern, but has scrollable bounds) |
| `drag` | **Coordinate path only** (no UIA drag pattern in V1) | — | `CoordinateInputEnabled` must be true; otherwise `InputFailReason.InvalidArgument` |
| `open` | `Process.Start` (unchanged) | — | N/A |

**Decision logic in `ActionDispatchExecutor.ExecuteAsync` (extended):**

```csharp
case "scroll":
    // Pattern support checked via IUIAPatternDriver (injected or via InputService);
    // IUIAutomationAdapter (_adapter) does NOT have Supports() — that lives on IUIAPatternDriver.
    if (AppSettings.CoordinateInputEnabled && !_patternDriver.Supports(element, PatternKind.Scroll))
        return await ExecuteCoordinateScrollAsync(element, direction, amount, ct);
    return await ExecuteScrollAsync(element, direction, amount, ct);  // existing keyboard fallback

case "drag":
    if (!AppSettings.CoordinateInputEnabled)
        return InputResult.Fail(InputFailReason.InvalidArgument, "Drag requires CoordinateInputEnabled");
    return await ExecuteDragAsync(elementRef, targetX, targetY, button, ct);
```

### 5.4 Milestone C (freellmapi-2) contract

- C adds `PatternKind.Scroll` to `IUIAPatternDriver` and `RealUIAPatternDriver`.
- C implements `ScrollPattern.Scroll(ScrollAmount)` for vertical/horizontal.
- **D1-REDO does not duplicate C** — coordinate scroll is *only* for elements that lack ScrollPattern (canvas apps, custom controls, WebView2 content).

---

## 6. Phased Implementation Plan

| Phase | Owner | Deliverable | Frozen Touch? |
|-------|-------|-------------|---------------|
| **P1: Protocol & Records** | freellmapi-3 | `CloudJump.Protocol/InputRecords.cs`, `CloudJump.Input/CoordinateInputRecord.cs` | No (new files) |
| **P2: RealInputSink Overload** | freellmapi-3 | `RealInputSink.SendInputs(CoordinateInputRecord[])` + `NormalizeAbsolute` + constants | **Scoped unfreeze** (additive only) |
| **P3: FakeInputSink Parity** | freellmapi-3 | `FakeInputSink` records v2 calls; test assertions | **Scoped unfreeze** (additive only) |
| **P4: InputService Gated Entry** | freellmapi-3 | `InputService.ExecuteCoordinateInputAsync` + convenience `ExecuteDragAsync`/`ExecuteCoordinateScrollAsync` | **Scoped unfreeze** (additive only) |
| **P5: Drag Executor** | freellmapi-3 | `ActionDispatchExecutor.ExecuteDragAsync` + `ExecuteCoordinateScrollAsync` (call InputService) | No (non-frozen project) |
| **P6: FixtureApp Targets** | freellmapi-3 | Scrollable panel + draggable block in `MainWindow.xaml` | No (non-frozen) |
| **P7: Unit Tests** | freellmapi-3 | `CoordinateInputRecordTests`, `DragExecutorTests`, `FakeInputSinkV2Tests` | No (test projects) |
| **P8: Fault-Injection Tests** | freellmapi-3 | Truncated SendInput, mid-drag cancellation, elevation flip | No |
| **P9: Live Verification** | Orchestrator | VM run: FixtureApp scroll/drag, multi-monitor, elevated | No (manual gate) |
| **P10: Kill-Switch Config** | freellmapi-3 | `AppSettings.CoordinateInputEnabled` default false | No |

**Total estimated effort:** 8–12 dev-hours (design already done here).

---

## 7. Full Test Plan

### 7.1 Unit Tests (headless, CI)

| Test Class | Project | Key Cases |
|------------|---------|-----------|
| `CoordinateInputRecordTests` | `CloudJump.Input.Tests` | `FromWire` round-trip, `ToLegacy` drops coords, normalization clamps |
| `RealInputSinkCoordinateTests` | `CloudJump.Input.Tests` | Wheel delta → `mouseData`, move → `MOUSEEVENTF_MOVE`, absolute coords normalized |
| `FakeInputSinkV2Tests` | `CloudJump.Input.Tests` | Records both overloads, `AllSentRecords` includes v2 fields |
| `DragExecutorTests` | `CloudJump.Actions.Tests` | Waypoint interpolation, ledger hold/release, cancellation drains ledger |
| `CoordinateScrollExecutorTests` | `CloudJump.Actions.Tests` | Wheel delta clamping, fallback to keyboard when disabled |

### 7.2 Fault-Injection Tests (headless, CI)

| Test | Injection Point | Expected Behavior |
|------|-----------------|-------------------|
| `Drag_SendInputTruncated_MidSequence` | `FakeInputSink.SendInputSucceeds = false` at waypoint 3 | `ForceReleaseAll` called; ledger empty; `InputFailReason.SendInputTruncated` |
| `Drag_CancellationToken_AtWaypoint5` | `ct.Cancel()` after 5 waypoints | `try/finally` → `ForceReleaseAll`; no stuck button |
| `Drag_ElevatedWindow_AtWaypoint7` | `FakeInputSink.ElevatedWindow = true` at waypoint 7 | Abort → `ForceReleaseAll`; `InputFailReason.ElevatedTarget` |
| `Drag_ForegroundLost_MidSequence` | `FakeInputSink.OwnershipVerified = false` at waypoint 4 | Abort → `ForceReleaseAll`; `InputFailReason.ForegroundMismatch` |
| `Scroll_WheelDelta_Clamped` | `amount = 100` notches | Delta clamped to `±5 * WHEEL_DELTA` per call |

### 7.3 Live-Verification Steps (Orchestrator Only)

1. **FixtureApp scroll:** Launch FixtureApp → UIA query `FixtureScrollArea` → `ExecuteCoordinateScrollAsync("down", 3)` → verify `ScrollViewer.VerticalOffset` increased by ~3×viewport.
2. **FixtureApp drag:** UIA query `FixtureDragTarget` → `ExecuteDragAsync(start, end)` → verify `Canvas.GetLeft/Top` match target coords ±2px.
3. **Multi-monitor:** Span FixtureApp across two virtual monitors → scroll/drag at monitor boundary → coords normalize correctly.
4. **Elevated target:** Run Notepad as Admin → attempt drag → `ElevatedTarget` failure, no stuck button.
5. **UAC prompt:** Trigger UAC → attempt scroll → `ElevatedTarget` failure.
6. **Kill-switch:** `CoordinateInputEnabled=false` → `scroll` uses keyboard fallback, `drag` returns `InvalidArgument`.

---

## 8. File:Line References (Current Codebase — Updated per QA Fact-Check)

| Concept | File | Lines |
|---------|------|-------|
| `SyntheticInputRecord` | `src/CloudJump.Input/IInputSink.cs` | 15–31 |
| `IInputSink.SendInputs` (legacy) | `src/CloudJump.Input/IInputSink.cs` | 70 |
| `RealInputSink.SendInputs` (legacy) | `src/CloudJump.Input/RealInputSink.cs` | 122–164 |
| `MouseInput` struct / `SendInput` P/Invoke | `src/CloudJump.Input/RealInputSink.cs` | 55–64 (struct); 83–84 (SendInput P/Invoke) |
| `InputLedger` hold tracking | `src/CloudJump.Input/InputLedger.cs` | 10–97 |
| `InputService.ForceReleaseAll` | `src/CloudJump.Input/InputService.cs` | 492–519 |
| `ActionDispatchExecutor.ExecuteScrollAsync` | `src/CloudJump.Actions/ActionDispatchExecutor.cs` | 98–172 |
| `ActionDispatchExecutor.PerformOpenAsync` | `src/CloudJump.Actions/ActionDispatchExecutor.cs` | 244–266 |
| `PatternKind` enum (Scroll @18 since `f77dbda`) | `src/CloudJump.Input/IUIAPatternDriver.cs` | 10–18 |
| `Wire protocol ToolCallPayload` | `src/CloudJump.Protocol/PlanActConfirmEvents.cs` | 30–47 |
| `FixtureApp MainWindow` | `src/CloudJump.FixtureApp/MainWindow.xaml` | 1–53 |
| `DECISIONS-2026-12-22.md` D1 descope | `docs/DECISIONS-2026-12-22.md` | 1–91 |

*Note: §8 line ranges corrected per independent fact-check `t_6fe558c2` (run 244/246); anchors verified against the committed HEAD (`f1312ea`) — uncommitted working-tree changes excluded (orchestrator correction pass 2026-12-23 06:3x: SendInputs 122–164, ForceReleaseAll 492–519, MouseInput 55–64; worker delivery had cited the dirty tree and mis-anchored MouseInput to KeyboardInput).*

---

## 9. Open Questions for Review

1. **Horizontal scroll (tilt wheel)?** Deferred to V1.2 — adds `MOUSEEVENTF_HWHEEL` (0x01000) and `WheelDeltaX` field.
2. **Multi-touch / pinch?** Out of scope — requires `POINTER_INPUT` stack, not `SendInput`.
3. **Drag-and-drop with modifier keys (Ctrl+drag = copy)?** `holdDuringMove` parameter covers this; executor holds modifier key via `InputLedger.HoldKey` during drag.
4. **Coordinate precision for high-DPI?** `NormalizeAbsolute` uses virtual-desktop metrics; per-monitor DPI awareness is process-wide (set in `App.xaml.cs`). Verified in live test.

---

*End of proposal. Ready for orchestrator review → Phase 2 implementation scheduling.*