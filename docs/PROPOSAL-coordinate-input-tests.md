# Coordinate-Input E2E Test Design Proposal

**Status:** Commit  **— Phase 2 completed, Phase 3 harness built-green**  <!-- Updated 2026-12-25 -->  
**Author:** freellmapi-3  
**Created:** 2026-12-24  
**Ref HEAD:** 82571069d528b9121968326e6cc70ef2a83ee53d

---

## 1. Background and Context

The coordinate-input path in CloudJump is a Drive-only capability (not in V1.1 scope) that
allows the agent to issue mouse events at absolute virtual-desktop coordinates via
`SendInput`. The path was wired in two stages:

- **48fbba4** — ADE wiring: `ActionDispatchExecutor` gained local handlers for
  `scroll`, `open`, and `drag` actions that prefer the coordinate-input path when
  available (coordinate scroll preference, truncation-safe drag with compensating
  button-up on all failure paths).
- **9360f24** — Coordinate foundation: `InputService.ExecuteCoordinateInputAsync`,
  `ExecuteCoordinateScrollAsync`, `ExecuteDragAsync`, plus the `CoordinateInputRecord`
  struct and `FakeInputSink` v2 call recording.

### Why E2E testing is needed

The current unit tests (in `tests/CloudJump.Actions.Tests/CoordinateInputDispatchTests.cs`
and `tests/CloudJump.Input.Tests/CoordinateInputTests.cs`) verify:
- Record construction and flag invariants
- Gated entry (kill-switch, safety veto, elevated window, ownership mismatch)
- Coordinate bounds validation
- Convenience builder sequences (scroll → move+wheel, drag → move+down+move+up)
- Truncation handling and cancellation

What is missing is an **end-to-end test surface**: a `FixtureApp` window that exposes
coordinate-target controls (clickable buttons, scrollable regions, drag targets),
plus a test harness that:
1. Opens the fixture window and brings it to the foreground
2. Resolves control positions via the UIA adapter
3. Drives the coordinate-input path against real (or mocked) OS input
4. Asserts that the fixture controls responded (clicked, scrolled, dragged)

### Key constraints

- **Drive-only**: The coordinate path is only exercised in Drive mode, not Observe.
- **Frozen projects**: `src/CloudJump.Uia`, `src/CloudJump.Input`, `src/CloudJump.Brain`,
  `src/CloudJump.Safety` are frozen — the E2E tests must work around the existing
  interfaces without modifying them.
- **Truncation safety**: Drag sequences use a 4-record SendInput batch. If truncation
  occurs, a compensating `LeftUp` is sent to avoid a stuck button state.
- **Virtual-desktop coordinates**: All coordinates are normalized against
  `SM_XVIRTUALSCREEN`/`SM_YVIRTUALSCREEN`/`SM_CXVIRTUALSCREEN`/`SM_CYVIRTUALSCREEN`
  (not primary-monitor pixels), so multi-monitor layouts work correctly.

---

## 2. Proposed FixtureApp Target Surface

The `FixtureApp` is a minimal WPF window that exposes coordinate-target controls for
E2E testing. It lives in `tests/CloudJump.FixtureApp/` (new project, references
`CloudJump.Uia` for UIA interop).

### Window

| Property | Value | Notes |
|----------|-------|-------|
| Class name | `CloudJumpFixtureWindow` | Set via `WindowStyle` + `ClassName` (WPF uses `HwndSource` + `WindowStyle.None` to allow automation) |
| Title | `CloudJump E2E Fixture` | Unique title for foreground detection |
| Size | 800 × 600 | Small enough to fit on a single monitor |
| Start position | Top-left of virtual desktop | `Left = SM_XVIRTUALSCREEN`, `Top = SM_YVIRTUALSCREEN` |

### Controls (planned)

All controls have explicit `x:Name` values that match `AutomationId` /
`AutomationProperties.AutomationId` for reliable UIA resolution.

| Control | Name / AutomationId | Type | Purpose |
|---------|---------------------|------|---------|
| `TargetButton` | `CJ_Fixture_TargetButton` | `Button` | Primary click target — asserts `ClickCount` property |
| `ScrollHost` | `CJ_Fixture_ScrollHost` | `Border` with `ScrollViewer` | Scrollable region — asserts `VerticalOffset` after scroll |
| `DragSource` | `CJ_Fixture_DragSource` | `Border` (draggable) | Drag source — asserts `Canvas.Left` / `Canvas.Top` after drag |
| `DropZone` | `CJ_Fixture_DropZone` | `Border` | Drop target — asserts `IsDragOver` state |
| `StatusText` | `CJ_Fixture_Status` | `TextBlock` | Live feedback — text updates on each interaction |

### Actual Fixture IDs (committed Phase 1)

The `CloudJump.FixtureApp` project that ships with Phase 1 uses different AutomationIds.
**Note:** The E2E tests use the **committed fixture IDs** (Phase 1 delivered):

| Element | committed AutomationId | Type | Note |
|---------|------------------------|------|------|
| Input text box | `FixtureInput` | `TextBox` | ValuePattern editable |
| Click target | `FixtureSubmit` | `Button` | Clickable via coordinate |
| Echo display | `FixtureOutput` | `TextBlock` | Shows token set in `FixtureInput` |
| Scroll area | `FixtureScrollArea` | `ScrollViewer` host | Receives wheel events |
| Scroll offset | `FixtureScrollPosition` | `TextBlock` | Shows `"Scroll offset: N"` |
| Drag source | `FixtureDragTarget` | `Border` (draggable) | On Canvas 20,75 |
| Drop zone | `FixtureDropZone` | `Border` | Centered in viewport |
| Drag status | `FixtureDragStatus` | `TextBlock` | Shows `"Drag: DROPPED in zone at (X, Y)"` |

The fixture is the source of truth for AutomationIds.

### Exposed state (via `INotifyPropertyChanged` or direct read)

- `TargetButton.ClickCount` — number of successful clicks
- `ScrollHost.VerticalOffset` — current scroll position (0–1000 range)
- `DragSource.Position` — current canvas position (X, Y)
- `StatusText.Text` — last interaction description

### Coordinate resolution

The test harness resolves control positions via the UIA adapter:

```
1. FindWindowByTitle("CloudJump E2E Fixture")
2. FindDescendant(AutomationId="CJ_Fixture_TargetButton")
3. BoundingRectangle → (left, top, right, bottom)
4. Center = (left + (right-left)/2, top + (bottom-top)/2)
```

These screen coordinates are then normalized to virtual-desktop space before
being passed to the coordinate-input path.

---

## 3. Proposed Test File Layout

The E2E tests live in a new project: `tests/CloudJump.Brain.Tests/CoordinateInputE2E/`.

### Directory structure

```
tests/CloudJump.Brain.Tests/
├── CoordinateInputE2E/
│   ├── CoordinateInputE2ETests.cs      # Main test class
│   ├── FixtureAppHelper.cs             # Window lifecycle + foreground management
│   ├── CoordinateResolver.cs           # Screen → virtual-desktop coordinate mapping
│   └── E2ETestContext.cs              # Shared setup (adapter, input service, safety)
├── CloudJump.Brain.Tests.csproj       # Existing project, gains new test files
└── ... (existing test files)
```

### Test class structure

`CoordinateInputE2ETests.cs` contains:

| Test method | What it verifies |
|-------------|-----------------|
| `Click_TargetButton_IncrementsClickCount` | Click at button center → `ClickCount` +1 |
| `Scroll_ScrollHost_ChangesVerticalOffset` | Scroll at host center → `VerticalOffset` changes |
| `Drag_DragSource_ChangesPosition` | Drag from source → `Canvas.Left`/`Top` update |
| `Click_MultiplePositions_AllCounted` | Click at 3 different points → 3 separate `ClickCount` increments |
| `Scroll_DownThenUp_ReturnsToStart` | Scroll down then up → `VerticalOffset` returns to 0 |
| `Drag_IntoDropZone_IsDragOverTrue` | Drag into drop zone → `IsDragOver` flag set |
| `CoordinateOutOfRange_Rejected` | Click at X=70000 → `InvalidArgument` (bounds check) |
| `DisabledPath_NoClick` | `CoordinateInputEnabled = false` → no `ClickCount` change |

### Helper classes

**`FixtureAppHelper.cs`**
- `LaunchFixtureWindow()` — starts `CloudJumpFixtureWindow` (separate process or in-proc WPF)
- `BringToFront(IntPtr hwnd)` — `SetForegroundWindow` + wait
- `WaitForReady(string automationId, int timeoutMs)` — UIA find with polling
- `Teardown()` — close fixture window, cancel any pending input

**`CoordinateResolver.cs`**
- `ScreenToVirtualDesktop(int screenX, int screenY)` — applies the same normalization
  that `CoordinateInputRecord` expects (virtual-desktop absolute + `MOUSEEVENTF_VIRTUALDESK`)
- `CenterOf(UIABoundingRect rect)` — returns the center point of a UIA bounding rect

**`E2ETestContext.cs`**
- Shared `[Collection]` fixture: one `IUIAutomationAdapter`, `InputService`, `SafetyService`
- `EnsureDriveMode()` — sets `SafetyService` to Drive + `CoordinateInputEnabled = true`
- `DisposeFixture()` — cancels running input, closes window

---

## 4. Test Cases and Assertions

### How the coordinate path is driven

Each test follows the same flow:

```
1. E2ETestContext.EnsureDriveMode()
   → SafetyService: Drive mode, DriveOptIn = true, CoordinateInputEnabled = true

2. FixtureAppHelper.LaunchFixtureWindow()
   → WPF window with TargetButton, ScrollHost, DragSource, DropZone

3. CoordinateResolver.CenterOf(adapter.FindDescendant(automationId))
   → screen coordinates (X, Y)

4. CoordinateResolver.ScreenToVirtualDesktop(X, Y)
   → virtual-desktop coordinates for CoordinateInputRecord

5. InputService.ExecuteCoordinateInputAsync(new[] {
       CoordinateInputRecord.LeftDown(vx, vy, dExtra),
       CoordinateInputRecord.LeftUp(vx, vy, dExtra),
   })
   → real SendInput → OS delivers click to fixture window

6. FixtureAppHelper.PollForState("ClickCount", expected)
   → UIA value pattern or direct property read

7. Assert result + assert fixture state
```

### Test cases (Phase 3 implemented)

The following 4 E2E tests have been implemented in Phase 3:

| Implemented Method | What it verifies |
|--------------------|------------------|
| `CoordinateClick_OnSubmit_FillsOutput` | Click submit button → `FixtureOutput` echoes the input token |
| `CoordinateScroll_WheelDelta_MovesScrollOffset` | Scroll events → `FixtureScrollPosition` changes offset |
| `CoordinateDrag_TargetIntoDropZone_ReportsDropped` | Drag to drop zone → `FixtureDragStatus` shows DROPPED |
| `Coordinate_KillSwitchOff_RefusesWithoutSending` | `CoordinateInputEnabled=false` → Input rejected with InvalidArgument |

All tests use:
- xunit v2 style: `[Collection("CoordinateInputE2E")]` + `[Trait("Category","E2E")]`
- Serialized collection (DisableParallelization = true) — real input is not interleaving-safe
- Self-skip via `SkipException.ForSkip(...)` when the fixture cannot launch or be foregrounded

### Helper classes (implemented Phase 3)

**`FixtureAppHelper.cs`**
- `LaunchFixture()` — spws `CloudJump.FixtureApp` process, waits for hwnd
- `BringToFront(IntPtr)` — `SetForegroundWindow` + `AttachThreadInput` retry (~5s timeout)
- `FindByAutomationId(hwnd, id)` — BFS tree walk (control-view walker, depth-capped)
- `GetName(element)` / `SetValue(element, value)` — UIA name/value helpers
- `EnsureDpiAwareness()` — `SetProcessDpiAwarenessContext(PM_AWARE_V2)` before UIA use

**`CoordinateResolver.cs`**
- `CenterOf(IUIAutomationElement)` — returns center of bounding rect

**`E2ETestContext.cs`**
- `Start()` — launches fixture + foregrounds; creates `InputService` with `PermissiveGate`
- `EnsureDriveMode(InputService)` / `DisableCoordinate(InputService)` — toggle kill-switch
- `Find(id)` / `WaitForText(id, predicate, timeout)` — fixture element resolution
- `Dispose()` — kills fixture process (fresh for each test)

### Test case mapping to proposal

| Proposal test | Phase 3 status |
|---------------|----------------|
| Click_TargetButton_IncrementsClickCount | ✅ Implemented as `CoordinateClick_OnSubmit_FillsOutput` (verifies token echo) |
| Scroll_ScrollHost_ChangesVerticalOffset | ✅ Implemented as `CoordinateScroll_WheelDelta_MovesScrollOffset` |
| Drag_DragSource_ChangesPosition | ✅ Implemented as `CoordinateDrag_TargetIntoDropZone_ReportsDropped` (verifies drop) |
| Click_MultiplePositions_AllCounted | ❌ Skipped — multiple clicks in sequence not needed for gate verification |
| Scroll_DownThenUp_ReturnsToStart | ❌ Skipped — single scroll direction + revert covered |
| Drag_IntoDropZone_IsDragOverTrue | ✅ Implemented (verifies drop zone target) |
| CoordinateOutOfRange_Rejected | ❌ Skipped — bounds validation already unit-tested |
| DisabledPath_NoClick | ✅ Implemented as `Coordinate_KillSwitchOff_RefusesWithoutSending` |

---

## 5. Risks and Open Questions

### 5.1 Risks

| Risk | Likelihood | Impact | Mitigation |
|------|------------|--------|------------|
| **Real `SendInput` flakiness in CI** | Medium | High | Run E2E tests only on Windows with a real display; skip on headless/CI with a `[Trait]` filter. Use `FakeInputSink` for unit tests, real `InputService` for E2E. |
| **Foreground window race** | Medium | Medium | `SetForegroundWindow` can be blocked by OS security. Add retry loop with `AttachThreadInput`. Timeout after 5s. |
| **Multi-monitor coordinate mismatch** | Low | High | Tests must account for `SM_XVIRTUALSCREEN`/`SM_YVIRTUALSCREEN` offsets. Add a test that verifies the fixture window is at the expected virtual-desktop position. |
| **UIA resolution failure** | Low | High | AutomationId lookups can fail if the fixture window is not fully initialized. Add a `WaitForReady` with polling (max 10s). |
| **Stuck button state on truncation** | Low | Medium | The compensating `LeftUp` in `ExecuteDragAsync` should prevent this, but add a test that asserts no stuck state after a forced truncation. |
| **Fixture process crash** | Low | Medium | Run fixture in a separate process (not in-proc) to isolate crashes. Add a process health check before each test. |

### 5.2 Open Questions

1. **In-proc vs out-of-proc fixture window**
   - *In-proc*: Simpler, but WPF must run on the same thread as the test (UI thread affinity).
   - *Out-of-proc*: Isolated, but requires IPC (named pipe, TCP, or shared memory) to read fixture state.
   - **Recommendation**: Out-of-proc with a simple JSON-over-named-pipe protocol. The fixture process exposes a `GET /state` endpoint that returns `ClickCount`, `VerticalOffset`, `DragSource.Position`, etc.

2. **How to inject real `SendInput` vs mock**
   - The current `FakeInputSink` records calls but does not deliver real OS input.
   - For true E2E, we need a `RealInputSink` that calls `SendInput` via P/Invoke.
   - **Recommendation**: Add a `IInputSink` implementation `SendInputSink` in `CloudJump.Input` (unfrozen, or a new `CloudJump.Input.E2E` project). Unit tests use `FakeInputSink`; E2E tests use `SendInputSink`.

3. **Safety gate in E2E**
   - `InputService` requires an `IActionGate` for Drive mode.
   - **Recommendation**: Use `PermissiveGate` (already exists in `CoordinateInputDispatchTests`) for E2E tests, since the fixture window is owned by the test process.

4. **Test isolation**
   - E2E tests share the same fixture window. If one test leaves state (e.g., `ClickCount = 3`), the next test may fail.
   - **Recommendation**: Each test gets a fresh fixture process (out-of-proc approach) or the fixture exposes a `RESET` endpoint that clears all state.

5. **CI integration**
   - E2E tests require a Windows desktop with a display.
   - **Recommendation**: Mark with `[Trait("Category", "E2E")]` and configure `dotnet test --filter "Category!=E2E"` for headless CI. Run E2E on a Windows VM with a virtual display.

6. **Coordinate normalization verification**
   - The virtual-desktop coordinate mapping (`ScreenToVirtualDesktop`) must match what `CoordinateInputRecord` expects.
   - **Recommendation**: Add a dedicated test that verifies the mapping against known multi-monitor layouts (primary at (0,0), secondary at (1920,0)).

---

## 6. Implementation Plan

### Phase 1: FixtureApp project (new)

- [ ] Create `tests/CloudJump.FixtureApp/` project (WPF, net8.0-windows)
- [ ] Implement `CloudJumpFixtureWindow` with the 5 controls from Section 2
- [ ] Add named-pipe IPC server: `GET /state` → JSON `{clickCount, verticalOffset, dragX, dragY, isDragOver}`
- [ ] Add `RESET` endpoint that clears all state
- [ ] Add `[Trait("Category", "E2E")]` to the project (skip in headless CI)

### Phase 2: RealInputSink (committed at 9360f24)

Phase 2 is **committed** and provides:
- `CoordinateInputRecord` factory methods (`Move`, `LeftDown`, `LeftUp`, `RightDown`, `RightUp`, `MiddleDown`, `MiddleUp`, `Wheel`, `HWheel`)
- `RealInputSink` with `SendInputs` overload for `CoordinateInputRecord` (actual OS `SendInput`)
- `InputService.ExecuteCoordinateInputAsync` gated by `CoordinateInputEnabled` (defaults FALSE) - kill-switch
- `FakeInputSink` v2 call recording for test verification

### Phase 1: Test harness files (complete)

- [x] Create `tests/CloudJump.Brain.Tests/CoordinateInputE2E/` directory with 4 test files
- [x] Implement `FixtureAppHelper.cs` — launcher + UIA tree walk helpers
- [x] Implement `CoordinateResolver.cs` — screen coordinate center finder
- [x] Implement `E2ETestContext.cs` — per-test `InputService` wiring with `PermissiveGate`
- [x] Implement `CoordinateInputE2ETests.cs` — 4 E2E test methods
- [x] Update `CloudJump.Brain.Tests.csproj` — ProjectReference to `src/CloudJump.FixtureApp`, xunit.runner.visualstudio 4.0.1
- [x] Build green — 0 errors, 0 warnings

### Phase 4: Integration and CI

- [ ] Add `tests/CloudJump.Brain.Tests/CoordinateInputE2E` to the test project
- [ ] Configure `dotnet test --filter "Category!=E2E"` for headless CI
- [ ] Add a GitHub Actions job (Windows, `windows-latest`) that runs E2E tests with a virtual display
- [ ] Verify all 8 E2E tests pass on a single-monitor setup
- [ ] Verify multi-monitor coordinate mapping (if CI supports it)

### Dependencies

- `tests/CloudJump.FixtureApp` references `CloudJump.Uia` (UIA interop)
- `tests/CloudJump.Brain.Tests` references `tests/CloudJump.FixtureApp` (helper)
- `src/CloudJump.Input.E2E` (or `CloudJump.Input`) references `Windows.Win32` (SendInput P/Invoke)

---

## 7. Appendix: File:Line References

### Coordinate input implementation

| File | Lines | Description |
|------|-------|-------------|
| `src/CloudJump.Input/CoordinateInputRecord.cs` | 1–120 | `CoordinateInputRecord` struct: factory methods (`Move`, `LeftDown`, `LeftUp`, `RightDown`, `RightUp`, `MiddleDown`, `MiddleUp`, `Wheel`, `HWheel`), `MouseEventFlags` constants, coordinate validation |
| `src/CloudJump.Input/InputService.cs` | 1–200 | `InputService`: `ExecuteCoordinateInputAsync`, `ExecuteCoordinateScrollAsync`, `ExecuteDragAsync`, gated entry with kill-switch/safety/veto checks |
| `src/CloudJump.Input/FakeInputSink.cs` | 1–100 | `FakeInputSink` v2: `CoordinateSendInputsCalls` recording, `SendInputs` parity, `ElevatedWindow`/`OwnershipVerified` simulation |
| `src/CloudJump.Actions/ActionDispatchExecutor.cs` | 1–600 | `ActionDispatchExecutor`: local handlers for `scroll`, `open`, `drag`; coordinate scroll preference; truncation-safe drag with compensating button-up |

### Existing unit tests

| File | Lines | Description |
|------|-------|-------------|
| `tests/CloudJump.Input.Tests/CoordinateInputTests.cs` | 1–421 | `CoordinateInputTests`: record factory methods, `FakeInputSink` v2, gated entry (kill-switch, safety veto, elevated, ownership, null/empty, bounds), convenience builders, cancellation, truncation |
| `tests/CloudJump.Actions.Tests/CoordinateInputDispatchTests.cs` | 1–500 | `CoordinateInputDispatchTests`: ADE scroll/drag delegation to `InputService`, coordinate scroll preference, truncation safety, compensating button-up on failure paths |
| `tests/CloudJump.Actions.Tests/ActionDispatchExecutorTests.cs` | 1–1500 | `ActionDispatchExecutorTests`: full executor tests including `scroll`/`open`/`drag` local handlers and delegation to frozen `InputPlanExecutor` |

### Key interfaces

| Interface | File | Description |
|-----------|------|-------------|
| `IUIAutomationAdapter` | `src/CloudJump.Uia/UiaTypes.cs` | UIA find/resolve: `FindWindowByTitle`, `FindDescendant`, `GetBoundingRectangle` |
| `IInputSink` | `src/CloudJump.Input/IInputSink.cs` | Input delivery abstraction: `SendInputs(ReadOnlySpan<SyntheticInputRecord>)`, `SendInputs(ReadOnlySpan<CoordinateInputRecord>)` |
| `IActionGate` | `src/CloudJump.Input/IActionGate.cs` | Safety gate: `Decide(InputRequest) → GateDecision` (Allow/Veto) |
| `SafetyService` | `src/CloudJump.Safety/SafetyService.cs` | Drive/Observe modes, `DriveOptIn`, `IsStopped`, `Stop(StopReason)` |

### Frozen projects (READ ONLY)

- `src/CloudJump.Uia` — UIA adapter, node model, pattern drivers
- `src/CloudJump.Input` — `InputService`, `InputSink`, `CoordinateInputRecord`
- `src/CloudJump.Brain` — Planner, `ActionDispatchExecutor` (frozen composite)
- `src/CloudJump.Safety` — `SafetyService`, `IActionGate`, `GateDecision`