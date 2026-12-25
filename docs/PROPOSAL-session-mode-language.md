# PROPOSAL — FB-14: Plain-language session-mode names & copy

**Task:** t_1c369088 (P1, DOCS-ONLY) · **Feedback:** docs/FEEDBACK-V1.1-TRIAL-2026-12-24.md:52
**Status:** proposal only — user sign-off required before any implementation.
**Committed anchor:** repo HEAD `87a980e` (2026-12-25). All code citations below are pinned to committed SHAs, per the t_aa48f72c lesson (never cite the live tree).

---

## 1. User feedback

> "The session modes don't make sense. what is dryrun plan what)? What is guide?
> what about background and drive? how would you use background?"

The tester met four mode names — DryRun, Guide, Background, Drive — with no
plain-language explanation of what each does or when to use it. The names are
engineer shorthand; nothing in the current UI answers "what will actually
happen on my machine in this mode?"

## 2. Code-verified semantics (committed HEAD only)

| Mode | Verified behavior | Committed anchor |
|---|---|---|
| **DryRun** | Plan only; executes nothing. Safe default (`ModeSettings.DefaultMode = SessionMode.DryRun`). | `src/CloudJump.Core/Settings/ModeSettings.cs` @ `fabd977` |
| **Guide** | Observe & narrate; read-only; never acts (fail-closed per D-16 Option A). Onboarding only accepts DryRun/Guide. | `src/CloudJump.App/Onboarding/OnboardingFlow.cs` @ `6f5feb0` (mode gate, lines ~46–55); D-16 in `docs/DECISIONS-OVERNIGHT-2026-12-23.md:222` |
| **Background** | Acts inside the target app via UIA accessibility patterns; the real pointer/keyboard never move. | `src/CloudJump.Core/Settings/ModeSettings.cs` @ `fabd977` (enum doc comment) |
| **Drive** | Real mouse/keyboard input injection; explicit opt-in gate (D-16 Tier 2; the `DriveOptInCheck` checkbox must be on before Drive can be selected). | `src/CloudJump.App/MainWindow.xaml` @ `27648cc` (Row 3: ModeCombo + DriveOptInCheck, ~lines 160–173) |

Note on the live tree: freellmapi-1's FB-18 UI-honesty batch (t_7b3dbe3d) adds
`src/CloudJump.App/Onboarding/SessionModeDescriptions.cs` with the first
honest wording and a main-UI mode indicator — that work is **not yet in
HEAD**. This proposal assumes it lands first and builds its copy to slot into
it; nothing here edits any App file.

## 3. Proposed plain-language names + one-line subtitles

Internal identifiers (`SessionMode.DryRun/Guide/Background/Drive`) stay
**unchanged** — only user-facing labels/subtitles change (compatibility note
in §6). Proposed pattern: **friendly name** shown large, **original mode name
kept in parentheses** so existing docs/screenshots still match, plus a
one-line subtitle.

| Mode | Display label | Subtitle |
|---|---|---|
| DryRun | **Rehearse (DryRun)** | Shows what it *would* do, step by step — touches nothing on your PC. |
| Guide | **Explain (Guide)** | Watches your screen and talks you through it — read-only, never acts. |
| Background | **Quiet mode (Background)** | Does the task for you inside the app — your mouse and keyboard stay put. |
| Drive | **Hands-on (Drive)** | Actually moves your mouse and types — full control, opt-in required. |

Rationale: each name states the *outcome* ("what happens to my machine") not
the mechanism. Mechanism detail (UIA patterns, input injection) moves to
tooltips where curious users can find it.

Default-mode recommendation copy (new, for onboarding): "Start with
**Rehearse**. When you're comfortable that the plans look right, switch to
**Quiet** for hands-off execution, or **Hands-on** (opt-in) for full control."

## 4. Copy placements

### 4.1 Onboarding mode choice (F1 surface)
- Each mode row gets its §3 label + subtitle verbatim, plus a "best for" line:
  - Rehearse — "Best for: first runs, untested commands, cautious setups." *(default, pre-selected)*
  - Explain — "Best for: learning what CloudJump can do, step-by-step guidance."
  - Quiet — "Best for: everyday tasks in one app, while you do something else."
  - Hands-on — "Best for: apps without accessibility support; needs the opt-in checkbox."
- Slot: onboarding dialog described in `docs/ONBOARDING.md`; in the live tree this is where FB-18's `SessionModeDescriptions.Describe()` already renders.

### 4.2 Main-UI mode display (FB-18 F2 surface — lands first)
- FB-18 (t_7b3dbe3d, freellmapi-1) adds a persistent active-mode indicator + "Change mode…" button at the top of `MainWindow.xaml` (currently Row 3 Settings-only @ `27648cc`, and FB-15 moves it to the main menu). Copy slots into FB-18's `SessionModeDescriptions.Indicator()`:
  - `Rehearse (DryRun) — plans only, nothing runs`
  - `Explain (Guide) — read-only narration`
  - `Quiet (Background) — works inside the app`
  - `Hands-on (Drive) — real input, opt-in`
- Failure/no-op notes (FB-18 F3) already name mode + endpoint; keep them as-is but have them use the §3 labels ("Recorded in Rehearse (DryRun)…").

### 4.3 Settings tooltips
- Mode dropdown tooltip (currently the long `DryRun = plan only; …` string @ `27648cc`) becomes: "Choose how CloudJump acts. Hover each mode for details. Default: Rehearse."
- Per-item tooltips on the ComboBox entries carry the §3 subtitle + mechanism detail:
  - Quiet (Background): "Uses Windows accessibility (UIA) to act inside the target app. Your pointer never moves. Safest way to get real work done."
  - Hands-on (Drive): "Sends real mouse and keyboard input. Requires the 'Enable real input' checkbox below. Only for apps Quiet mode can't reach."
- Drive opt-in checkbox tooltip: "Allow Hands-on (Drive) mode: CloudJump will move your real mouse and type on your real keyboard. Off = cannot select Drive."

## 5. Implementation notes (for the follow-up task, after sign-off)

- Copy lives only in user-facing string sites: onboarding dialog, mode
  indicator, tooltips. No enum, settings-key, or log-format changes.
- Coordinates with FB-15 (mode selector promoted to main menu) and FB-18
  (t_7b3dbe3d) — implementer must rebase on those landings and edit
  `SessionModeDescriptions.cs` rather than duplicating strings.
- Suggested sequencing: FB-18 → FB-15 → this copy pass (single file, low risk).

## 6. Compatibility

- Internal identifiers unchanged: `SessionMode` enum values, settings JSON,
  log lines, and test names keep DryRun/Guide/Background/Drive verbatim
  (`fabd977`).
- Display labels include the original name in parentheses, so release notes,
  support docs, and this feedback thread stay matchable.
- No schema, packaging, or protocol impact.

## 7. Risks & open questions for the user

1. **Rename vs. annotate:** this proposal keeps the engineer names in
   parentheses. If the user prefers *replacing* the names entirely (cleaner
   UI, but breaks continuity with existing docs/screenshots), §3 labels drop
   the parenthetical — user call.
2. **"Quiet" naming:** tested only against the trial feedback; alternatives
   considered: "Assist", "Silent", "Auto". "Quiet" was chosen because it
   literally describes what's different (your mouse stays quiet/still).
3. **Default-mode copy:** proposal recommends Rehearse as the stated default
   on onboarding. Should the recommendation be stronger (e.g. "we recommend
   staying in Rehearse for your first week")?
4. **Localization:** if non-English UI is planned, parenthetical English mode
   names may be undesirable — deferred until localization is a goal.
5. **Drive opt-in wording:** "real mouse and keyboard" is deliberately
   concrete/slightly alarming; confirm the tone is acceptable.
6. **Dependencies:** copy cannot land until FB-18 (t_7b3dbe3d) is committed;
   FB-15 changes the same XAML region, so serialization is required.
