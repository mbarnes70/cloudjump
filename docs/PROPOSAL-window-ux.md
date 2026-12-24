# FB-8 (T6b) Window UX — Implementation-Ready Design
*(minimize-to-tray, compact layout, taskbar hiding — gated on T6a clean-shutdown landing)*

**Author:** freellmapi-4
**Status:** Draft — implementation-ready; GATED on T6a (t_51d0942f) landing
**Date:** 2026-12-24
**Code read at:** HEAD `a8d48fdacf0f1bb78d651cef2a66d82f9c3c3e10`; **re-verified
byte-identical at `2cd55066a6f9d79e145bdb263fd4b676ce436cf3`** (the two commits
in between — e46a094, 2cd5506 — are docs-only; every cited code file is
unchanged, confirmed via `git diff --stat a8d48fd..2cd5506`)

Scope source: FB-8 (`docs/FEEDBACK-V1-TRIAL-2026-12-22.md:98-102`) — shrink window,
compact layout, minimize to system tray (not taskbar). Interaction note FB-9
(`docs/FEEDBACK-V1-TRIAL-2026-12-22.md:118-119`): if X is rewired to
minimize-to-tray, the REAL exit path (tray Exit) must still do a CLEAN shutdown.

> **In-flux warning:** `src/CloudJump.App/MainWindow.xaml.cs` is being actively
> edited by T6a (F1, task t_51d0942f — clean shutdown `ShutdownAsync`). All
> MainWindow.xaml.cs citations below are to **HEAD `a8d48fd`** (code unchanged
> at `2cd5506`); areas touched by T6a are marked ⚠️T6a. T6b implementers MUST
> re-verify line anchors and the landed `ShutdownAsync` signature after T6a
> merges — this design's shutdown contract (§4) is written against T6a's card
> scope, not its uncommitted diff. The uncommitted T6a diff was observed to be
> in motion during this design pass (77 insertions/28 deletions at first read,
> 10/6 after ~30 min — run #307 mid-rewrite after 3 infra-crashed runs), so
> treat ANY description of its current shape as transient.

---

## 1. Current window inventory

### 1.1 Window size — set in code, not XAML

`MainWindow.xaml:1-6` — the `<Window>` element declares **no** `Width`, `Height`,
or size constraints. All sizing lives in `App.xaml.cs`:

| Mechanism | Location | Value |
|---|---|---|
| `AppWindow.Resize` (DIPs) | `App.xaml.cs:51` | `SizeInt32(1200, 600)` |
| Win32 `SetWindowPos` (physical px) | `App.xaml.cs:64-65` | `1800 x 600` |
| Comment explaining the double-enforce hack | `App.xaml.cs:60-63` | "Resize is unreliable during OnLaunched ... at 150% scaling, 1200 DIPs = 1800 physical pixels" |

The `SetWindowPos` value is a **hardcoded physical-pixel guess** assuming 150%
scaling: on a 100%-scaling display the window opens 1800 px wide (far wider than
the 1200-DIP intent); on 150% it is exactly 1200 DIPs. This DPI inconsistency is
part of the "window too large" complaint (FB-8, `docs/FEEDBACK-V1-TRIAL-2026-12-22.md:99`).

The title bar is the **default WinUI 3 title bar** — no `ExtendsContentIntoTitleBar`
anywhere in `MainWindow.xaml:1-6` — so the X / minimize buttons are OS-provided
(see §3 for the rewiring consequences).

### 1.2 Layout structure (MainWindow.xaml, HEAD `a8d48fd`)

Root is a 6-row `Grid` (`RootGrid`, `MainWindow.xaml:7`, row definitions
`MainWindow.xaml:8-15`), dark theme `#FF1E1E1E`, padding 8:

| Row | Content | XAML lines | Height behavior |
|---|---|---|---|
| 0 | Connections card (LLM + TTS endpoint/model/key + Test buttons + status dots) | `17-82` | Auto (~250 px rendered: header + 3 LLM rows + 2 TTS rows + borders/padding) |
| 1 | Task input (`Height=80`, `MainWindow.xaml:99`) + Run / Stop / Test-confirmation buttons + Auto-proceed checkbox + Guide narration strip | `84-118` | Auto |
| 2 | Confirmation pills `ItemsControl` (empty when idle) | `120-150` | Auto |
| 3 | Settings `Expander`, `IsExpanded="False"` hardcoded (`MainWindow.xaml:153`), inner `ScrollViewer MaxHeight=400` (`:154`) — mode selector, capture exclusions, voice/STT, safety toggles, update check | `152-268` | Auto (≈36 px collapsed) |
| 4 | **Star row** (`Height="*"`, `MainWindow.xaml:13`): left = PhaseLabel + Steps `Timeline` ListView (no height cap, `:280`) + 6-clock timing block (`:298-372`, `RunTimelineList MaxHeight=180` at `:341`, "no timing log yet" placeholder `:370-371`); right = Task Panel column **fixed 300 px** (`:274`) with `TaskListView Height=350` (`:379`) + Mark Done / Clear Done | `270-401` | **`*` — absorbs ALL leftover vertical space** |
| 5 | Status line + Copy-replay-path button | `403-415` | Auto |

### 1.3 Where the empty space is (and what should fill it)

1. **Row 4's `*` row (`MainWindow.xaml:13`, `:271`)** stretches to fill whatever
   the other rows leave over. When idle, the left column is nearly empty: the
   Steps `Timeline` ListView has no items and no cap (`:280`), and the timing
   table shows only "no timing log yet" (`:370-371`). Result: a large blank band
   across the lower-left of the window — the primary "empty space" FB-8 saw.
2. **The 6-clock timing block (`MainWindow.xaml:298-372`)** is always visible and
   consumes ~240 px (header + column headers + `MaxHeight=180` list) even when
   there is no timing log — it competes with the star row instead of yielding to it.
3. **`TaskListView Height=350` (`MainWindow.xaml:379`)** is a fixed 350 px inside
   a Row 4 that, at a 600-px-tall window, has only ~100-150 px of real height
   after rows 0-3 — the Task Panel is clipped/cramped while the left side sits
   empty. (The window does not scroll; `RootGrid` is a plain `Grid`.)
4. **Settings are hidden by default** (`IsExpanded="False"`, `MainWindow.xaml:153`)
   with no persistence — every launch the user must re-expand to reach mode /
   voice / safety controls. Not "empty space" per se, but part of the layout
   feeling unbalanced.

What currently fills the space: nothing when idle — the content model has no
idle-state placeholder for the timeline area, and the timing table is
always-on regardless of whether a run has produced telemetry.

### 1.4 ⚠️T6a in-flux areas of MainWindow.xaml.cs

- HEAD `OnWindowClosed` (`MainWindow.xaml.cs:1658` at HEAD): disposes update
  service, session factory, frame provider, composition, overlay; fire-and-forget
  `_voice.DisposeAsync()` (`MainWindow.xaml.cs:1680` at HEAD). T6a is replacing
  this body with a call to a new `ShutdownAsync` (uncommitted working-tree diff
  at read time: `ShutdownAsync` + `ShutdownTimeoutMs = 5000` const + guarded
  sequence; `OnWindowClosed` body reduced to `_ = ShutdownAsync();`).
- Fields T6a's sequence uses: `_cts` (`MainWindow.xaml.cs:48`, cancelled at
  `:1558`, `:1632`), `_runningTask` (`MainWindow.xaml.cs:49`, assigned `:1418`).
- **T6b does not edit MainWindow.xaml.cs logic at all** — §4 defines the
  call-site contract only. Layout edits (§3.6) are in MainWindow.xaml, which T6a
  does not touch.

---

## 2. Tray infrastructure inventory (P0-1)

All tray code shipped in Phase 0 (`fabd977`) and is present in the v0.1.0 trial
build (verified: `git merge-base --is-ancestor fabd977 v0.1.0` → yes).

### 2.1 `src/CloudJump.App/Tray/TrayIcon.cs` (389 lines, HEAD-clean)

Pure Win32 `Shell_NotifyIcon` P/Invoke, no third-party NuGet (class docs
`TrayIcon.cs:7-17`).

| Capability | Status | Location |
|---|---|---|
| Icon | ✅ extracted from the process exe via `ExtractIconEx`, fallback OS app icon; tooltip "CloudJump" | `TrayIcon.cs:154-176`, tooltip `:125` |
| Callback plumbing | ✅ hidden message-only window (`HWND_MESSAGE`) + `SetWindowLongPtrW` WndProc subclass; private msg `0x8000+42` | `TrayIcon.cs:76`, `:212-240`, `:242-260` |
| Left-click / double-click → `OpenRequested` event | ✅ | `TrayIcon.cs:86`, `:250-253` |
| Right-click → context menu **Open / ─ / Exit** | ✅ native `TrackPopupMenuEx` with `TPM_RETURNCMD` | `TrayIcon.cs:291-320` (items `:300-302`, dispatch `:311-319`) |
| `ExitRequested` event | ✅ | `TrayIcon.cs:87`, fired `:316-318` |
| Show / hide | ⚠️ not in TrayIcon — done by **App** handlers (§2.2) | — |
| Removal | ✅ `Dispose` → `NIM_DELETE` + `DestroyWindow` + `DestroyIcon` | `TrayIcon.cs:322-346` |
| Balloons/toasts | ❌ struct fields exist (`szInfo` etc., `TrayIcon.cs:58-66`) but no API/method wires them | — |
| Menu extensibility | menu items are hardcoded IDs `Open=40001`, `Exit=40002` (`TrayIcon.cs:349-353`); adding items = additive edit here | — |

### 2.2 Wiring in `src/CloudJump.App/App.xaml.cs` (114 lines, HEAD-clean)

| Behavior | Location | Notes |
|---|---|---|
| Tray created + registered at launch | `App.xaml.cs:72`, `:85-92` | registered once, lives for process lifetime |
| Tray activate → restore | `App.xaml.cs:73-77` | `OpenRequested` → `_mainWindow.AppWindow.Show(); _mainWindow.Activate();` |
| **X (close) → hide to tray** | `App.xaml.cs:69` + `:96-101` | `AppWindow.Closing` handler cancels (`args.Cancel = true`, `:99`) and hides (`sender.Hide()`, `:100`). Comment at `:68`: "Closing the window hides it to the tray instead of exiting." |
| Tray Exit → **bare `Exit()`** | `App.xaml.cs:78-83` | disposes tray, then `Application.Exit()` — **no clean-shutdown sequence** (this is what §4 rewires) |
| Second-instance relaunch → restore | `SingleInstanceGuard.cs:96-100` | named-pipe signal → `window.AppWindow.Show(); window.Activate();` (guard wiring `App.xaml.cs:25-36`) |
| Unhandled exception → keep alive | `App.xaml.cs:103-107` | `e.Handled = true` "keep the app alive in Phase 0" |

### 2.3 What this means for FB-8

Minimize-to-tray on **X already exists** at HEAD and was already in the v0.1.0
trial build. The user-facing gap behind FB-8 ("minimize should go to the system
tray (toolbar), **not the taskbar**", `docs/FEEDBACK-V1-TRIAL-2026-12-22.md:100-101`)
is therefore:

1. **Taskbar button behavior on hide is unverified/likely wrong** — WinUI 3
   `AppWindow.Hide()` does not guarantee taskbar-button removal; needs VM
   verification and, if the button lingers, a `WS_EX_TOOLWINDOW` ex-style toggle
   (§3.2). This is the crux of "not the taskbar".
2. **The minimize button (—) still minimizes to the taskbar** — default title bar,
   no interception. FB-8 wants minimize → tray too (§3.3).
3. **Tray Exit does not do a clean shutdown** (§4; T6a prerequisite).
4. **Window is too large / empty** — layout + sizing redesign (§3.6).

---

## 3. Minimize/restore wiring plan (exact files + insertion points)

Files T6b touches (all inside `src/CloudJump.App/**` + `tests/CloudJump.App.Tests/**`;
see §6 walls): `App.xaml.cs`, `MainWindow.xaml` (additive layout only),
`SingleInstanceGuard.cs`, two NEW files under `Tray/`, one new test file.

### 3.0 New file: `src/CloudJump.App/Tray/TrayLifecycle.cs` — testable state machine

Keep all WinUI types out of the decision logic so it is unit-testable headless
(§5). Pure C#, no WinUI references:

```csharp
internal enum TrayState { Running, HiddenToTray, ShuttingDown, Exited }

internal sealed class TrayLifecycle
{
    // Injected effects (App.xaml.cs wires these to real WinUI calls):
    //   hideToTray, showFromTray, disposeTrayIcon, invokeShutdownSequence
    // Transitions:
    //   OnCloseRequested()  : Running -> HiddenToTray        (X button)
    //   OnMinimizeRequested(): Running -> HiddenToTray       (— button, §3.3)
    //   OnActivateRequested(): HiddenToTray -> Running       (tray click / menu Open / relaunch)
    //   OnExitRequested()   : any -> ShuttingDown -> Exited;
    //                         calls disposeTrayIcon() THEN invokeShutdownSequence()
    //                         EXACTLY ONCE (Interlocked guard); later calls are no-ops.
}
```

Decision rule (the one thing tests must pin): **exit disposes the tray icon
before invoking the shutdown sequence, and the sequence is invoked at most once
per process regardless of how many Exit/close events arrive.**

### 3.1 `App.xaml.cs` — route everything through `TrayLifecycle`

- Insertion point: `OnLaunched`, replacing the inline handlers at
  `App.xaml.cs:73-83`. Create one `TrayLifecycle` instance; wire effects:
  - `hideToTray` → `appWindow.Hide()` (+ ex-style handling, §3.2)
  - `showFromTray` → `appWindow.Show(); mainWindow.Activate();` (+ ex-style
    restore; single method `ShowFromTray()` used by BOTH restore paths, §3.4)
  - `disposeTrayIcon` → `_tray.Dispose(); _tray = null;` (keep current ordering
    at `App.xaml.cs:80-81`)
  - `invokeShutdownSequence` → §4 contract (T6a seam + App-level guard)
- `OnWindowClosing` (`App.xaml.cs:96-101`): keep the `args.Cancel = true` +
  hide behavior; body becomes `lifecycle.OnCloseRequested()` dispatched to the
  UI thread (Closing fires on UI thread already; keep it synchronous).

### 3.2 Taskbar hiding (the "not the taskbar" half)

- **Step 1 (VM verification first):** with X→hide already wired
  (`App.xaml.cs:96-101`), observe whether the taskbar button disappears after
  `AppWindow.Hide()`. Orchestrator VM run.
- **Step 2 (implement if button lingers — expected case):** in
  `ShowFromTray`/`hideToTray` effects, toggle the extended window style on the
  main HWND before hiding and restore before showing:
  - hide: `SetWindowLongPtrW(hwnd, GWL_EXSTYLE, GetWindowLongPtrW(...) | WS_EX_TOOLWINDOW)`
    then `Hide()`;
  - show: clear `WS_EX_TOOLWINDOW`, then `Show()+Activate()`.
  - P/Invoke lives in the new `Tray/TrayLifecycleInterop.cs` or inline in
    `App.xaml.cs` next to the existing `SetWindowPos` import
    (`App.xaml.cs:109-114`) — implementer's choice, keep it additive.
- Do NOT attempt COM taskbar manipulation (ITaskbarList) — ex-style toggle is
  sufficient and has no COM-lifetime risk.

### 3.3 Minimize button (—) → tray

Default title bar, so there is no managed minimize event. Intercept at the Win32
level:

- **New file** `src/CloudJump.App/Tray/MinimizeInterceptor.cs`:
  `SetWindowSubclass` (comctl32) on the main window HWND; in the subclass proc,
  catch `WM_SYSCOMMAND` with `wParam == SC_MINIMIZE (0xF020)` → invoke
  `lifecycle.OnMinimizeRequested()` and **return without calling the base
  subclass proc** (so the window never actually minimizes); everything else
  forwards to `CallWindowProcDefSubclass`.
- **Insertion point:** `App.xaml.cs` `OnLaunched`, after
  `_mainWindow.Activate()` (`App.xaml.cs:41`) and after the HWND is available
  (`App.xaml.cs:39-40`); register before tray registration (`:85`).
- **Decision (pre-made so the worker need not re-derive):** ship the
  interceptor; if VM verification shows subclassing the XAML-island window is
  unreliable (messages double-handled or lost), **drop the interceptor and keep
  X→tray as the only minimize path** — do NOT fall back to a custom title bar
  (out of scope, high regression risk on a hotspot file).

### 3.4 Restore paths — centralize

Three restore entry points must all end in the same `ShowFromTray()` effect:

1. Tray left-click / double-click → `OpenRequested` (`TrayIcon.cs:250-253`) →
   `App.xaml.cs:73-77` (rewired in §3.1).
2. Tray context-menu "Open" (`TrayIcon.cs:300`, `:313-315`) → same event.
3. Second-instance relaunch → `SingleInstanceGuard.cs:96-100` currently calls
   `window.AppWindow.Show(); window.Activate();` directly. **Change:** add an
   `Action? onActivate` parameter to `SingleInstanceGuard.TryAcquire`
   (`SingleInstanceGuard.cs:36`), invoked instead of the inline Show/Activate
   (`SingleInstanceGuard.cs:96-100`); `App.xaml.cs:25-36` passes
   `ShowFromTray`. Additive, behavior-identical when no callback is supplied
   (keep a null-check fallback to the current inline code so the guard stays
   testable standalone).

### 3.5 Tray icon lifetime

Keep as-is: registered once at launch (`App.xaml.cs:72-92`), icon present for
the whole process life — consistent with "companion app stays out of the way".
The icon is removed only on the real-exit path (§3.0 ordering) and in
`TrayIcon.Dispose` (`TrayIcon.cs:322-346`). No changes needed in TrayIcon.cs
itself; the existing `OpenRequested`/`ExitRequested` events are sufficient.

### 3.6 Window shrink + compact layout (MainWindow.xaml — ADDITIVE edits only)

`MainWindow.xaml` is a KNOWN HOTSPOT (`docs/CONVENTIONS.md`, directory ownership
section): additive edits only, never reformat/reorganize.

1. **Sizing** (`App.xaml.cs`):
   - `App.xaml.cs:51`: `Resize(new SizeInt32(1200, 600))` →
     `Resize(new SizeInt32(960, 560))` (proposed default; VM-tunable ±20%).
   - `App.xaml.cs:64-65`: replace the hardcoded `1800, 600` physical values with
     DPI-scaled values: `physical = dip * GetDpiForWindow(hwnd) / 96`
     (new P/Invoke `GetDpiForWindow`, user32; Windows 10 1607+). Keeps the
     existing "Resize is unreliable during OnLaunched" enforcement
     (`App.xaml.cs:60-63`) but removes the 150%-scaling assumption.
2. **Timing block → collapsed Expander** (`MainWindow.xaml:298-372`): wrap the
   six-clock grid in an `<Expander Header="Timing (6 clocks)" IsExpanded="False">`
   (keep the existing Refresh button + status TextBlock `:306-313` inside the
   expander content). Saves ~210 px of idle vertical space; the header row keeps
   the section discoverable. Additive: the inner grid markup is unchanged.
3. **Task panel height** (`MainWindow.xaml:379`): `TaskListView Height="350"` →
   `Height="160"`. Fits Row 4 at the new default height; the ListView already
   scrolls internally.
4. **Connections card → collapsible, default expanded**
   (`MainWindow.xaml:17-82`): wrap the card content in
   `<Expander Header="Connections" IsExpanded="True">` so users can collapse it
   once configured. **No settings persistence in T6b** — persisting the state
   would require a `CloudJump.Core` settings change (freellmapi-3's directory,
   `docs/CONVENTIONS.md` ownership table) — out of T6b's wall; file as follow-up
   if the user wants it. Default-expanded preserves the FB-4/FB-6 status-light
   visibility that T1 shipped (`MainWindow.xaml:52-53`, `:77-78`).
5. **Idle placeholder (OPTIONAL, skip unless VM says otherwise):** a
   "No steps yet — type a task and press Run" TextBlock in the Steps area,
   visibility driven from code-behind where `_steps` is mutated. Marked optional
   because binding a count-based visibility cleanly touches the hotspot file's
   binding surface.

Layout math sanity (why 960x560 works): fixed rows 0+1+2+3+5 ≈ 470 px rendered
with Connections expanded; timing collapsed + TaskListView 160 leaves Row 4
≈ 300-350 px of usable space for PhaseLabel + Timeline + Task Panel. With
Connections collapsed the user gains another ~220 px. Exact numbers are
VM-tunable; the structure (what yields, what caps) is the design decision.

---

## 4. Shutdown interaction contract (FB-8 ↔ T6a)

**Rule: T6b never duplicates, redefines, or patches the shutdown sequence. It
only changes WHO INVOKES it and WHEN.**

### 4.1 T6a's contract (reference, from task t_51d0942f card scope + in-flight diff)

T6a adds one deterministic shutdown sequence — `ShutdownAsync` on `MainWindow`
(name per the card; re-verify landed signature) — that performs, in order:

1. cancel background loops (`_cts`) and join the running task with a bounded
   timeout;
2. dispose the voice composition, which kills/awaits the `whisper-server.exe`
   child (bounded timeout);
3. dispose composition / overlay;
4. stop the update check + dispose the update service, dispose the real session
   factory, stop the frame provider;
5. terminate the app (`Application.Current.Shutdown()` / process exit — exact
   API is T6a's call; the in-flight diff at read time used
   `Application.Current.Shutdown()`, earlier crashed runs migrated toward
   `Application.Current?.Exit()` — ⚠️ verify what landed).

T6a wires `OnWindowClosed` → the sequence (in-flight diff: `_ =
ShutdownAsync();`). T6a's card explicitly requires "a clean seam so T6b can
rewire X later without redoing your sequence". **T6b's prerequisites (verify at
start, do not assume):**

- **P1.** The sequence is invocable from `App.xaml.cs` (internal/public on
  `MainWindow`, or an equivalent App-reachable seam). If T6a landed it
  private-only with no seam, request changes on T6a — do not edit
  MainWindow.xaml.cs from T6b.
- **P2.** The sequence is **idempotent** (second invocation is a no-op or
  harmless). This matters because of the re-entrancy loop below. If the landed
  code lacks a guard, T6b's App-level guard (§4.2) still makes the tray path
  safe, but file a note for the orchestrator.

### 4.2 Tray Exit flow (the change T6b makes)

Current (HEAD): `ExitRequested` → `_tray.Dispose()` → `Exit()`
(`App.xaml.cs:78-83`) — bare exit, no sequence.

New flow (all in `App.xaml.cs` + `TrayLifecycle`, §3.0/§3.1):

```
tray "Exit" (TrayIcon.cs:302, :316-318)
  → TrayLifecycle.OnExitRequested()
      1. Interlocked guard: first caller only (see re-entrancy below)
      2. disposeTrayIcon()            // icon vanishes immediately; ordering
                                      // kept from App.xaml.cs:80-81
      3. invokeShutdownSequence()     // T6a's seam — NOTHING else added
  → T6a's sequence runs to completion and terminates the process
```

- **`Application.Exit()` / `Exit()` must be removed from the tray Exit path**
  (`App.xaml.cs:82`). The sequence's own final step (4.1 item 5) is the only
  termination call on this path.
- **Re-entrancy hazard (why the App-level guard is mandatory):** the sequence's
  final step closes the app → windows close → `Window.Closed` fires →
  `OnWindowClosed` → T6a's `_ = ShutdownAsync()` fires a SECOND invocation.
  The `TrayLifecycle` Interlocked guard ensures the tray path invokes the seam
  at most once; T6a's internal guard (P2) is the second line of defense for
  other close paths. Neither guard may block the other's legitimate first call.
- **No extra kill timer in T6b.** Termination boundedness is T6a's contract
  (per-step timeouts, `ShutdownTimeoutMs` in the in-flight diff). T6b must not
  add a competing `Environment.Exit` failsafe — if the orchestrator wants a
  hard-kill safety net, that is a T6a-scope change request, not T6b.
- **X button keeps its current behavior** (hide to tray, `App.xaml.cs:96-101`).
  The tray Exit menu item is the ONLY real-exit path. Discoverability note for
  the release notes: tooltip already says "CloudJump" (`TrayIcon.cs:125`);
  consider "CloudJump — right-click: Open / Exit" as a one-string tweak
  (optional, `TrayIcon.cs:125`).

### 4.3 What must NOT change (hard list)

- T6a's sequence internals: step order, cancellation/join logic, whisper-child
  kill/await, disposal ordering, timeouts, termination API.
- `OnWindowClosed`'s new body (T6a's `_ = ShutdownAsync();` wiring).
- The fire-and-forget-race fix T6a is making to `_voice.DisposeAsync()`
  (HEAD `MainWindow.xaml.cs:1680`).
- TrayIcon.cs event surface (`OpenRequested`/`ExitRequested`,
  `TrayIcon.cs:86-87`) — T6b consumes it as-is.
- Single-instance mutex/pipe semantics (`SingleInstanceGuard.cs:23-24`) — only
  the activation callback (§3.4) is added.

---

## 5. Test plan

### 5.1 Headless unit tests (T6b worker, `tests/CloudJump.App.Tests/`)

The test project references `CloudJump.App` and runs headless xunit
(`tests/CloudJump.App.Tests/CloudJump.App.Tests.csproj`; existing precedent:
`SafetyCompositionTests.cs` tests composition logic without a window). WinUI
types (`Application`, `Window`, `AppWindow`) cannot be instantiated headless,
so **all decision logic lives in `TrayLifecycle` (§3.0) with injected effects**
and is tested there.

**New file: `tests/CloudJump.App.Tests/TrayLifecycleTests.cs`**

| Test | Pins |
|---|---|
| `CloseRequested_HidesToTray` | X → `HiddenToTray`, hide effect called once |
| `MinimizeRequested_HidesToTray` | — button → same path as X (§3.3) |
| `ActivateRequested_RestoresFromTray` | `HiddenToTray` → `Running`, show effect called |
| `ActivateRequested_WhileRunning_NoOp` | no double-show |
| `ExitRequested_DisposesTrayBeforeShutdown` | ordering: dispose effect recorded before shutdown effect |
| `ExitRequested_InvokesShutdownExactlyOnce` | single invocation despite double call |
| `ExitRequested_SecondCallAfterExit_NoOp` | guard holds in `Exited` state |
| `CloseRequested_AfterExit_NoRevive` | no transition back to `Running` after exit started |

Use a recording-fakes list for the four injected effects (order-sensitive).
No VM, no window, no P/Invoke. Note: test csproj sets
`TreatWarningsAsErrors=true` — keep the new code warning-clean.

**Not unit-testable headless** (by design, they are thin Win32/WinUI shells):
the `MinimizeInterceptor` subclass proc, ex-style toggles, `AppWindow`
Show/Hide calls — these are glue; VM verification covers them (§5.2). T6a's
own shutdown-sequence tests (cancellation observed, child kill/await, dispose
ordering — required by the t_51d0942f card) are NOT re-done here.

### 5.2 VM-only verification (orchestrator-only, per repo convention)

1. X → window hides AND taskbar button disappears (§3.2 step 1 verdict);
   restore via tray click → window returns with focus, taskbar button back.
2. Tray right-click menu renders; Open/Exit work; icon removed after Exit.
3. Minimize button (—) → tray, not taskbar (§3.3); if dropped, confirm X→tray
   still clean.
4. Tray Exit → process fully gone (Task Manager), `whisper-server.exe` gone,
   no Windows uninstall forced-kill prompt — combined with T6a's VM follow-up
   (t_51d0942f card: "install → run → X → uninstall WITHOUT forced-kill").
5. New default size 960x560 at 100% and 150% DPI scaling; no clipped Task
   Panel; timing expander collapses/expands correctly.
6. Second-instance relaunch while hidden → window restores (§3.4 path 3).

### 5.3 Build/test commands (T6b worker)

```
dotnet build src/CloudJump.App/CloudJump.App.csproj -c Release   # 0 errors
dotnet test  tests/CloudJump.App.Tests/CloudJump.App.Tests.csproj -c Release
git diff --stat -- src/CloudJump.Uia src/CloudJump.Input src/CloudJump.Brain src/CloudJump.Safety   # empty
```

---

## 6. Ownership walls for the T6b implementer

- **Own:** `src/CloudJump.App/**` (App.xaml.cs, MainWindow.xaml additive layout
  edits, SingleInstanceGuard.cs callback param, new `Tray/TrayLifecycle.cs`,
  optional `Tray/MinimizeInterceptor.cs`) + `tests/CloudJump.App.Tests/**`
  (new test file). Same wall T6a had — but T6b starts only AFTER T6a lands, so
  rebase on T6a's merged state, never on HEAD `a8d48fd` blindly.
- **Zero edits:** frozen projects (`src/CloudJump.Uia`, `CloudJump.Input`,
  `CloudJump.Brain`, `CloudJump.Safety`), `src/CloudJump.Core` (settings-key
  persistence is out of scope, §3.6 item 4), `docs/` (except this proposal),
  `packaging/`, solution files, csproj versions.
- **Hotspots:** `MainWindow.xaml` — additive edits only, no reformat
  (`docs/CONVENTIONS.md`). `App.xaml.cs` — T6a may also have touched it;
  re-read before editing.
- **Gate:** do not start until t_51d0942f is complete; verify prerequisites
  P1/P2 (§4.1) first.

---

## Appendix A — citation list (all verified 2026-12-24 against HEAD `a8d48fd`)

| Claim | Citation |
|---|---|
| FB-8 requirements | `docs/FEEDBACK-V1-TRIAL-2026-12-22.md:98-102` |
| FB-8↔FB-9 interaction note | `docs/FEEDBACK-V1-TRIAL-2026-12-22.md:118-119` |
| Window element, no size attrs, default title bar | `src/CloudJump.App/MainWindow.xaml:1-6` |
| RootGrid 6 rows; row 4 = `*` | `src/CloudJump.App/MainWindow.xaml:7-15` (`:13`) |
| Connections card | `src/CloudJump.App/MainWindow.xaml:17-82` (status dots `:52-53`, `:77-78`) |
| Task input row, Height=80 | `src/CloudJump.App/MainWindow.xaml:84-118` (`:99`) |
| Pills row | `src/CloudJump.App/MainWindow.xaml:120-150` |
| Settings expander collapsed, MaxHeight=400 | `src/CloudJump.App/MainWindow.xaml:152-268` (`:153`, `:154`) |
| Row 4 grid, 300px task column | `src/CloudJump.App/MainWindow.xaml:270-275` (`:274`) |
| Timeline ListView uncapped | `src/CloudJump.App/MainWindow.xaml:280` |
| 6-clock timing block, MaxHeight=180, empty text | `src/CloudJump.App/MainWindow.xaml:298-372` (`:341`, `:370-371`) |
| TaskListView Height=350 | `src/CloudJump.App/MainWindow.xaml:379` |
| Status row | `src/CloudJump.App/MainWindow.xaml:403-415` |
| Resize(1200,600) | `src/CloudJump.App/App.xaml.cs:51` |
| SetWindowPos(1800,600) + DPI comment | `src/CloudJump.App/App.xaml.cs:60-66` |
| Closing→cancel+hide wiring | `src/CloudJump.App/App.xaml.cs:68-69`, `:96-101` |
| Tray create/register | `src/CloudJump.App/App.xaml.cs:72`, `:85-92` |
| Tray OpenRequested→Show+Activate | `src/CloudJump.App/App.xaml.cs:73-77` |
| Tray ExitRequested→Dispose+Exit() | `src/CloudJump.App/App.xaml.cs:78-83` (`:82`) |
| Unhandled-exception keep-alive | `src/CloudJump.App/App.xaml.cs:103-107` |
| SetWindowPos P/Invoke + flags | `src/CloudJump.App/App.xaml.cs:109-114` |
| TrayIcon events | `src/CloudJump.App/Tray/TrayIcon.cs:86-87` |
| TrayIcon.Register / NIM_ADD / tooltip | `src/CloudJump.App/Tray/TrayIcon.cs:95-138` (`:125`, `:129`) |
| Icon extraction | `src/CloudJump.App/Tray/TrayIcon.cs:154-176` |
| Callback window + WndProc subclass | `src/CloudJump.App/Tray/TrayIcon.cs:212-260` |
| Left/double-click → Open | `src/CloudJump.App/Tray/TrayIcon.cs:250-253` |
| Right-click menu Open/Exit + dispatch | `src/CloudJump.App/Tray/TrayIcon.cs:291-320` (`:300-302`, `:311-319`) |
| Menu item IDs | `src/CloudJump.App/Tray/TrayIcon.cs:349-353` |
| TrayIcon.Dispose (NIM_DELETE) | `src/CloudJump.App/Tray/TrayIcon.cs:322-346` |
| Balloon struct fields unused | `src/CloudJump.App/Tray/TrayIcon.cs:58-66` |
| Second-instance restore (Show+Activate) | `src/CloudJump.App/SingleInstanceGuard.cs:96-100` |
| Guard TryAcquire signature | `src/CloudJump.App/SingleInstanceGuard.cs:36` |
| OnWindowClosed (HEAD) | `src/CloudJump.App/MainWindow.xaml.cs:1658` (HEAD numbering) |
| _cts / _runningTask fields | `src/CloudJump.App/MainWindow.xaml.cs:48-49` (HEAD) |
| v0.1.0 trial contained tray + resize fix | `git merge-base --is-ancestor fabd977 v0.1.0` / `f4bb70b v0.1.0` → both yes; v0.1.0 = `6c6981e` (2026-12-22) |
| T6a shutdown scope (sequence, seam, tests) | kanban card t_51d0942f body, Scope items 1-4 |
| Hotspot rule for MainWindow | `docs/CONVENTIONS.md` (directory ownership section) |
| Test project setup | `tests/CloudJump.App.Tests/CloudJump.App.Tests.csproj` |