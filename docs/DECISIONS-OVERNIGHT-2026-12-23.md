# Overnight Decision Log — 2026-12-22/23

User stepped away ~00:55 ET with explicit permission: "you have my permission to
make any decisions that are needed to keep work progressing, just keep a log of
any decisions that you make." Cron watch `8d381b0b6971` (every 25 min) stays on.
Handoff doc (`docs/HANDOFF-2026-12-22.md`) updated at every milestone.

Format: one entry per decision — timestamp ET, decision, rationale, scope limits.
Newest at the bottom.

---

## D-01 (2026-12-23 00:55) — Nightly work order locked in
Priority order overnight: (1) verify + integrate A+B `t_6a0eac47` (done 00:08,
unverified — worker done is not evidence); (2) monitor F4 QA `t_34a4aad9`;
(3) monitor C-REDO `t_25319b46` (F2) and D1-REDO `t_fe6f5770` (F3) — both are
REDO deliveries with ANTI-REVERT rules, verify line-by-line when done;
(4) hold the FB-1..FB-9 feedback batch (file tasks only after user confirms
final list — standing user directive); (5) keep handoff doc current.
Rationale: user's stated sequencing — feedback batch after A+B, before C/D ship.

## D-02 (2026-12-23 00:55) — V1.1 ship gate defined
V1.1 will NOT be released tonight even if A+B verifies clean: the user's
feedback batch (FB-1..FB-9) must ship WITH or BEFORE it per their sequencing
("address these issues ... before we continue on C/D"), and several FB items
(settings/API key) block a usable trial. Tonight = integrate + verify + prepare,
no public release without the user's morning review, UNLESS a release-blocking
opportunity appears (e.g. user explicitly asks). Release pipeline stays ready.

## D-03 (2026-12-23 00:55) — Frozen-project unfreeze policy for tonight
C-REDO (`t_25319b46`) carries a granted scroll-scoped unfreeze of Uia+Input+
Brain. Overnight rule: any frozen-project diff from C must be reviewed
line-by-line by orchestrator BEFORE commit; anything touching click/type/press/
drag/coords/gate semantics = reject + REDO. D1 (`t_fe6f5770`) must have ZERO
frozen diff (proposal + FixtureApp only).

## D-04 (2026-12-23 00:55) — VM live runs remain orchestrator-only
No worker gets VM/live-desktop access overnight. Smoke tests (trial-smoke.ps1,
9/9 pattern) are orchestrator-run only. Rationale: standing constraint; also
avoids WinRM credential sprawl across worker profiles.

## D-05 (2026-12-23 00:55) — F4 load cap respected
freellmapi-4 (shares orchestrator's Qwen4 inference box): max ONE concurrent
light task. Currently `t_34a4aad9` (QA, read-only). If orchestrator
responsiveness degrades, pause F4. No new F4 tasks tonight unless QA completes
and a genuinely light follow-up exists.

## D-06 (2026-12-23 01:55) — C-REDO test gap: commit impl + file scoped follow-up, not full REDO
C-REDO `t_25319b46` passed implementation verification (frozen diff strictly
scroll-scoped, line-by-line; build+suite green) but did NOT deliver the
acceptance-criteria unit tests for the ScrollPattern path. Decision: commit the
verified implementation (`f77dbda`) and file **C-TESTS `t_84ae3ae9`** (F2, tests
only, src edits forbidden without prior orchestrator OK) instead of a full
task REDO. Rationale: the implementation is sound and independently verified;
a REDO would risk re-touching verified frozen code overnight; the gap is
additive (missing tests), so a scoped follow-up closes it with less blast
radius. The done task got an evidence comment noting the gap + follow-up id.

## D-07 (2026-12-23 01:58) — Push V1.1 commits to public origin/main
Repo is already PUBLIC and prior V1 commits were pushed; pushing the three
verified V1.1 commits (`59d9d7e`, `f77dbda`, `01039fa`) matches established
practice. This is NOT a release — no tag, no release assets, no announcement
(D-02 gate intact). Worker probe junk (.inspect/, InspectTypes.cs — F2's
reflection probes for the ScrollPattern interop types, run finished) deleted
from the tree root to keep git status clean.

## D-08 (2026-12-23 03:45) — Guide-mode alignment: scroll AND open fail-closed in Guide
QA `t_34a4aad9` (completed 03:29, verdict "conditionally shippable") confirmed the
round-1 kill-switch bypass is closed, but flagged the residual Guide-mode divergence:
(i) Guide+confirmed `scroll` delegates presses to the inner frozen executor where
`SafetyService.Decide` vetoes ALL Guide input ("guide mode never acts",
SafetyService.cs:166) → confirmation is dead code, user gets a confusing downstream
failure; (ii) Guide+confirmed `open` EXECUTES Process.Start — the only acting path
in Guide mode anywhere in the system. Decision: ALIGN WITH THE FROZEN GATE — in
Guide mode both scroll and open are rejected BEFORE any confirmation prompt.
Rationale: the frozen "guide never acts" invariant is the authoritative safety
contract; A+B's deliberate divergence (ADE:125-130 comment) was never blessed by
the user or the V1.1 spec, is internally inconsistent (open executes, scroll
doesn't), and aligning is fail-closed + removes dead code. Alternative (bless the
deviation / make Guide a confirm-then-execute mode) is a PRODUCT decision — added
to the user-review list; if the user wants it, it ships as an explicit spec
amendment later, not an overnight unilateral change. Fix batch filed to F1 (A+B
owner) together with QA findings F4 (amount cap 1–20 + recorded validation errors
+ turn-number pass-through) and F5-a (test side effect: the Guide-open test
performs a REAL Process.Start and empirically spawns msedge.exe on every suite
run — injectable launcher seam required; two stray msedge.exe PIDs observed after
QA's 01:49 run, confirmed exited by 03:49).

## D-09 (2026-12-23 03:50) — D2 proposal review verdict: REVISION required, D-phase2 stays gated
Orchestrator reviewed docs/PROPOSAL-coordinate-input.md (F3's D1-REDO delivery,
01039fa). Direction sound (ledger pairing + ForceReleaseAll, per-waypoint
elevation/ownership re-checks, kill-switch default false, phased plan). TWO
BLOCKERS: (1) frozen-project contradiction — header claims "ZERO frozen edits" but
P1/P2/P3 add files to and edit RealInputSink + FakeInputSink INSIDE the frozen
CloudJump.Input project; revision must either request an explicit ADDITIVE-ONLY,
coordinate-scoped unfreeze (D-03 protocol: orchestrator line-reviews the frozen
diff pre-commit; InputService/SafetyService/Brain/Uia untouched) or re-architect
all coordinate code into a non-frozen project. (2) Gate bypass — §2.4 has
ActionDispatchExecutor calling the RealInputSink overload DIRECTLY after
"safety pre-checks", skipping InputService's Validate + Decide + elevation +
ownership gate; the coordinate path must go through a gated seam. Also §6 P10
(DESIGN.md §6.3 edit) reassigned to orchestrator (workers never edit
orchestrator-owned docs). Revision task filed to F3; parallel read-only
citation fact-check filed to F4 (light, within D-05 cap now that QA is done).
D-phase2 implementation scheduled ONLY after the revision passes review.

## D-10 (2026-12-23 03:55) — QA routing + C-TESTS verified/committed + F3 finding → user review
QA findings routed: F1 (mouse-wheel) confirmed FIXED in committed code; F2
residual → D-08; F4 residual (no amount cap vs C's 1–20; double-recording with
turnNumber 0; unrecorded parse errors) + F5-a (real browser launch from a unit
test) → F1 fix batch (D-08); F6 test-gap backlog (amount shapes, target shapes,
direction casing, delegation edges, duplicate test) → folded into the F1 fix
batch where cheap, remainder stays a future tests task; F3 (MED-HIGH, `open` has
no target validation — arbitrary ShellExecute, prompt-injection → arbitrary-exec
vector, dangerous targets unconfirmed in Background/Drive) → NOT an overnight
code change: it's a product/safety-policy decision (which schemes need
confirmation in which modes). A docs-only policy proposal task filed to F3
(docs/PROPOSAL-open-target-validation.md: threat model, gating audit, options,
recommendation) and F3 added to the user-review list alongside the D-02 ship gate.
Mitigating facts verified: Arguments never passed (FileName only), kill-switch +
Decide still apply, no parity regression vs V1, V1.1 ship gated on user review.
C-TESTS `t_84ae3ae9` (F2) completed 03:39 and VERIFIED per protocol: 24 new tests
diff-reviewed (substantive asserts: Validate direction/amount 0/21, background
dispatch, Drive rejection, pattern-precedence dispatch, direction mapping,
Supports-false/driver-throw fallbacks, stale-ref, element-disappeared); zero
frozen diff; Input.Tests 47/47, Brain.Tests 195/195, FULL SUITE 946/946 green
(Release) re-run by orchestrator → committed `648f763`. F2's honest disclosure
accepted: RealUIAPatternDriver amount-mapping tests skipped because the fake
already maps internally and extraction from src/ was out of scope for a
tests-only task (correct call; optional future test work).
## D-11 (2026-12-23 05:35) — A+B QA fix batch verified + committed `b7a2a9a`
`t_8bd00d0e` (F1) verified per protocol: diff-reviewed all 4 fixes in
ActionDispatchExecutor.cs — Guide scroll/open rejected BEFORE any confirmation
(frozen invariant restored; dead confirm branches removed); injectable
processLauncher seam (ctor param, defaults Process.Start); amount cap 1-20
matching InputPlanExecutor with recorded PlanExecutionException for non-integer;
real turnNumber passed to inner press. Actions.Tests 36/36 green re-run (Release);
zero frozen-project diff; RecordingLauncher stub confirmed in every open test —
no real process/browser launches remain in the suite (QA finding F5-a closed).

## D-12 (2026-12-23 05:40) — D2 revision: design APPROVED, commit HELD for citation fixes; D-phase2a GO
`t_53d8a086` (F3) resolved both D-09 blockers soundly: Option A additive-only
coordinate-scoped unfreeze of CloudJump.Input + gated InputService.
ExecuteCoordinateInputAsync entry (Validate -> Decide -> elevation/ownership ->
IsStopped -> ledger -> sink, ForceReleaseAll try/finally); executor no longer
touches the sink directly. BUT the revision carries a FALSE claim (line ~505:
"QA fact-check confirmed all line ranges verified accurate" — fact-check t_6fe558c2
completed AFTER the revision and contradicts it: 6/12 §8 rows mismatched,
PatternKind "no Scroll yet" false, §5.3 sketch calls IUIAutomationAdapter.Supports
which does not exist — contract is on IUIAPatternDriver @48/Scroll @69; InputResult
naming wrong — Ok/Fail + InputFailReason, no SendInputFailed/Failure). Decision:
design approved, doc NOT committed until corrected; F3 citation-fix task
`t_aa48f72c` filed with F4's verified anchors + code-wins verification rule.
D-phase2 (implementation) UNBLOCKED as design-gate: `t_aa528392` (F2) filed —
P1-P4+P7+P8+P10 with the granted additive-only Input unfreeze (D-03 line-review
protocol), kill-switch default FALSE, Actions/FixtureApp wiring deferred to
D-phase2b. Worker must verify every proposal citation against code (known-bad
§8); code wins over proposal.

## D-13 (2026-12-23 05:45) — open-target proposal committed as review artifact; C-path QA filed
`t_7130d3a2` (F3) verified: 5-section spec met, threat model + gating audit
anchored to 59d9d7e, Tier 2 (A+B+D+E) recommendation + task-ready change list,
explicit no-code-until-user-tier statement. Committed `f4b1606` (docs-only review
artifact; tier choice remains USER decision per D-10). Note carried to user-review
list: Guide-path details superseded by b7a2a9a (open rejected in Guide
pre-confirmation); the Background/Drive no-confirmation gap stands. Roster:
F1 -> independent read-only QA of C ScrollPattern path (`t_6d767ae7`, mirrors
A+B QA which caught real bugs); F4 idle this beat (cap respected; just finished
the 2-run fact-check).

## D-14 (2026-12-23 06:40) — Citation-fix delivered; 3 §8 rows corrected by orchestrator, proposal COMMITTED `09615f9`
`t_aa48f72c` (F3) done 06:19. Verification vs HEAD `f1312ea`: false QA claim
replaced, §5.3 sketch routes via IUIAPatternDriver.Supports @48, InputResult
Ok/Fail + InputFailReason naming fixed (zero SendInputFailed refs), §5.2
re-anchored 98-172, PatternKind/ToolCallPayload/SyntheticInputRecord/
PerformOpenAsync rows all confirmed correct. THREE §8 rows wrong and fixed
by orchestrator before commit: SendInputs cited 134-176 and ForceReleaseAll
504-531 — both are F2's UNCOMMITTED working-tree positions (+12 shift from
in-progress D2a edits); HEAD actuals are 122-164 / 492-519. MouseInput cited
68-76 = KeyboardInput struct body; actual MouseInput is 55-64 (contradicted
the doc's own §2). Not a REDO: 3 line numbers, design content already
approved (D-09); corrections + lesson (cite committed HEAD, never the live
tree while workers have uncommitted edits) recorded on the task. Proposal
Revision 2 now COMMITTED — D2 design doc of record. D-phase2a `t_aa528392`
(F2) and C-QA `t_6d767ae7` (F1) still running; F3 free, F4 idle.

## D-15 (2026-12-23 08:00) — D-phase2a VERIFIED + COMMITTED `9360f24` (w/ orchestrator VIRTUALDESK fix); C-QA verdict SHIPPABLE accepted
`t_aa528392` (F2) done 07:37 after 2 internal SDL rounds (4 findings, all fixed
in run 251: record extended with SyntheticInputRecord semantic fields, sink
derives flags via ComputeFlags, IsStopped test added, misleading comment fixed).
D-03 line-by-line review: unfreeze strictly additive (zero changes to existing
methods/signatures), zero diff Brain/Uia/Safety, zero edits Actions/FixtureApp,
kill-switch CoordinateInputEnabled default FALSE (ctor + GeneralSettings +
SafetyComposition.Create overload), all gates fail-closed (validate -> kill-switch
-> Decide w/ IsStopped veto -> elevation -> ownership -> try/finally
ForceReleaseAll -> sink). ONE deviation found + FIXED by orchestrator pre-commit:
ComputeFlags omitted MOUSEEVENTF_VIRTUALDESK (0x4000) required by proposal
§2.1-§2.3 — NormalizeAbsolute maps into virtual-desktop space, so without the
flag SendInput interprets coords in primary-monitor space (multi-monitor
mis-placement — exactly the risk the proposal claims to eliminate). Fixed all
branches + pinning test AllKinds_CarryAbsoluteAndVirtualDeskFlags + record X/Y
doc clarified (pixels in, normalized in sink). NOT a REDO: one-flag design-
conformance fix inside the granted scope, verified by tests. Evidence: build
0W/0E; Input.Tests 71/71; FULL SUITE 978/978 (13 assemblies). ADJUDICATIONS:
(a) gated entry hardcodes Mode=InputMode.Drive => coordinate input is
Drive-session-only under current Decide (Background vetoes drive-class input —
fail-closed, architecturally consistent); Background coordinate policy added to
USER-REVIEW list, not a defect. (b) No ledger hold for coordinate batches (grant
forbade InputLedger changes) — truncated-batch button-hang risk is a D-phase2b
design item. (c) HWheel factory emits MOUSEEVENTF_WHEEL (no axis field) —
advisory. (d) SafetyComposition.Create(AppSettings,…) overload untested — wire
in App composition during D-phase2b.
`t_6d767ae7` (F1) C-QA ACCEPTED: 7/7 PASS, SHIPPABLE; advisory gaps -> F3
hardening batch. Citation correction posted: Check-1 mis-attributes ADE scroll
to f77dbda (it landed in 59d9d7e); verdicts unaffected.
FOLLOW-UPS FILED: D-phase2b ADE wiring (F1, Drive-only coordinate path +
Background keyboard fallback kept), Input.Tests boundary hardening (F3), D2a
independent read-only QA (F4, light/cap-OK). V1.1 ship remains gated (D-02);
user-review list now 4 items: (1) open-target tier, (2) Guide confirm-then-
execute spec, (3) FB-1..FB-9 final list, (4) coordinate-input Background policy.

## D-16 (2026-12-23 08:35) — USER DECISIONS on the 4 review items (morning)
User reviewed and decided: **(1) open-target validation = TIER 2** (scheme
allowlist + dangerous-target forced confirmation in all modes + sanitization +
audit log) — implementation tasks may be filed. **(2) Guide mode = OPTION A**
(fail-closed, never acts) — the current committed behavior stands; no spec
amendment; improvement noted: Guide rejection should explicitly say "Guide mode
is read-only — switch to Drive to let me act". **(4) Coordinate-input
Background policy = OK as is** (Drive-only coordinate path; keyboard fallback
covers Background) — no change for V1.1. (3) FB-1..FB-9 list: user requested
the consolidated list for review before final sign-off — shown 08:35.

## D-17 (2026-12-23 08:50) — FB batch FILED (user: "put all of this in queue")
User confirmed: no new feedback items; FB-9 exit behavior = **minimize to tray
+ show a tray tooltip**. Batch filed with file-ownership walls:
- **T1 `t_31e06aca`** (F1): Settings redesign + API key (DPAPI) + model
  dropdown + connection status lights + error surfacing (FB-3/4/6). Queued
  behind F1's running D-phase2b `t_05e9f38c` (cap 1/profile).
- **T2 `t_00253bd8`** (F2): Open-target Tier 2 (user-approved) — RUNNING.
- **T3 `t_ee3a9377`** (F3): copy de-jargon ("pill") + whisper setup proposal
  doc. Queued behind F3's C-hardening `t_946159d0`.
- **T4 `t_a78c4924`** (F4): whisper packaging evidence probe (read-only).
  Queued behind F4's D2a QA `t_56246417`.
- **T5 (batch QA + VM smoke)** NOT filed yet — fires when a worker frees
  (no-idle principle: queue slot held, not a task).
FB-8 (window/tray UX) and FB-9 (clean exit + whisper child kill) are NOT yet
separately filed: FB-9's fix touches App shutdown path which overlaps T1's
file ownership — will file after T1 lands, OR fold into T1 if orchestrator
deems the wall clean. FB-8 likewise pairs with FB-9. Decision deferred to
T1 delivery review (next beat).
Decision log + handoff updated; batch commit gated on verification per
protocol (worker done ≠ evidence).

## D-22 (2026-12-23 ~14:55) — T2 UNBLOCKED + committed; drag contamination quarantined
User asked for a status update; investigation found T2 blocked on shared-tree
build breakage. Root cause chain: F1's crashed D-phase2b drag work left
`ActionDispatchExecutor.cs` referencing `UiaElementState` — a type that was
**never defined anywhere** (HEAD or tree) — blocking every build. F2's Tier 2
diff had been contaminated with that same drag work (both edited the shared
ADE file).
**Resolution (orchestrator):**
1. Extracted pure Tier 2 (Safety files + open-path hunks + F2's 35 tests)
   into an isolated worktree; rebuilt two missing seams (`config` local,
   `_sessionIdProvider`) by hand.
2. **Verified: build GREEN, 920/920 tests pass (Release).**
3. Committed as `de4f20c` on main; T2 marked complete with credit to F2.
4. Restored ADE to the clean version (drag code quarantined to
   `scratch/ade-contaminated-backup.patch`); F3 (3rd attempt at drag wiring,
   run 263) notified with re-implementation requirements incl. "define
   UiaElementState / use existing element types, keep Tier 2 block intact."
**Remaining known breakage (NOT T2):** F1's in-flight T1 removed
`AppSettings.Provider` while `ConfigStore.cs`/`SettingsValidator.cs` still
reference it — F1 is actively running (run 262) and owns that fix.

## D-18 (2026-12-23 ~10:35) — t_bbe6883d VERIFIED + committed 083b0e1; tree-interference findings
- **t_bbe6883d (F2, D-phase2b App-side kill-switch) verified + committed
  `083b0e1`** (4 files, +61/-2): MainWindow stores AppSettings + calls the
  settings-aware `SafetyComposition.Create` overload; ConfigStore adopts
  `General.CoordinateInputEnabled` in the merge path; RoundTripTests pins the
  round-trip; 3 wiring tests pin switch->InputService. Isolated worktree at
  a1360f0 + ONLY the task files: **App.Tests 47/47, Core.Tests 76/76** —
  matches the completion note exactly. Frozen paths untouched by these files.
- **TREE INTERFERENCE (investigated, unresolved culprit):** F2's
  `tests/CloudJump.App.Tests/SafetyCompositionTests.cs` (created 09:09,
  confirmed present by TWO independent sessions at 09:43 (F2's own git status)
  and 10:03 (F3's git status)) was DELETED between 10:03 and 10:26 — never
  committed. F2's delivery was genuine (post-completion existence confirmed);
  orchestrator REBUILT the 3 tests from the committed seam and included them
  in 083b0e1. No REDO filed. Candidate actors: a parallel orchestrator session
  (committed a1360f0 at 10:13) or a worker cleanup — NOT F2's run (ended 09:23).
- **Frozen-wall echo:** `src/CloudJump.Input/InputTypes.cs` carried
  `InputActionKind.Drag` + `DragStartRef/DragEndRef` additions at 10:03
  (FROZEN project; F1's task wall says zero Input edits, no new grants).
  Reverted by 10:26 — frozen Input diff now EMPTY. F1's current ADE diff uses
  only committed `CoordinateInputRecord` types. WATCH: if F1's delivery
  re-adds Drag types to InputTypes.cs => wall violation at verification.
- **COLLISION WARNING:** `t_05e9f38c` (F1, D-phase2b scroll/drag) and
  `t_00253bd8` (F2/T2, Tier 2 open-target) BOTH own `src/CloudJump.Actions/**`
  and run concurrently on the shared tree (different regions of
  ActionDispatchExecutor.cs). Commit attribution must be line-by-line at both
  deliveries. T2's Safety edits (RiskModel/SafetyConfig/RiskClassifier, +221
  in tree) are task-granted (T2 body owns src/CloudJump.Safety/**, per
  user-approved D-16 Tier 2) — scoped unfreeze, line-by-line review at delivery.

## D-19 (2026-12-23 ~11:35) — F3 hardening committed `687fd50`; T2 serialization plan; F2 dependency-wait; F4 QA + probe delivered

- **F3 C-hardening VERIFIED + committed `687fd50`:** t_946159d0 (F3) scroll-amount
  1/20 boundary tests. Orchestrator re-ran: Input.Tests **73/73**, Brain.Tests
  **197/197** (matches worker note). Selective commit = F3's two test files only.
  DEVIATION: task wall required ADDITIVE-only, but F3 restructured 3 existing tests
  (`Scroll_Fails_WhenPatternNotSupported`, `Scroll_Fails_WhenDriverCallFails`,
  `Scroll_StaleRef_FailsStepWithClearReason`). No coverage lost (all names present in
  HEAD + working tree); suites green. Deviation ACCEPTED + flagged for user review;
  no REDO.
- **T2 (t_00253bd8) state + serialization:** F2's Tier 2 is fully in the shared tree —
  `src/CloudJump.Safety/**` (+221: RiskClassifier/RiskModel/SafetyConfig; task-granted
  scoped unfreeze per D-16), `ActionDispatchExecutor.cs` (14 Tier-2 symbols),
  `ActionDispatchExecutorTests.cs` (+425). T2 remains BLOCKED: F1's t_05e9f38c drag work
  references undefined `UiaElementState` (ActionDispatchExecutor.cs:609/612, uncommitted),
  breaking the merged build, and both tasks own `src/CloudJump.Actions/**` (collision
  warned D-18). Plan: SERIALIZE — wait for F1 to land + fix the tree, then verify/commit
  T2 (Safety+Actions) and F1 drag together with line-by-line attribution. Do NOT commit
  T2's half now (Actions tests can't build while `UiaElementState` unresolved).
- **F2 dependency-wait (no-idle logged):** F2 has no buildable work — T2 blocked, and T1
  (App Settings, t_31e06aca) can't build because `CloudJump.App` references the broken
  `CloudJump.Actions`. Forcing T1 onto F2 now would yield unverifiable edits. F2 waits on
  the F1 dependency; resume T2 the moment the tree is green.
- **F4 delivered both light tasks:** t_56246417 (D2a QA) review round 1 APPROVED — verdict
  "conditionally shippable" (artifact lens; re-verified vs `9360f24`, 0W/0E, 71/71).
  t_a78c4924 (whisper packaging probe) = high-quality READ-ONLY delivery (5-section note,
  cited against `a1360f0`; external claims live-re-verified: whisper-bin-x64 SHA-pin
  `ecca07b2…`, HF model LFS-oid match, whisper.cpp+ggml MIT). Zero repo edits (wall
  honored). F4 flagged stale tooltips claiming "app never auto-launches" whisper
  (MainWindow.xaml:172, VoiceSettings.cs:36) contradict the P2-38 launch path — code wins;
  cleanup candidate.
- **Ownership note (minor):** `src/CloudJump.App/MainWindow.xaml` carries a 2-line de-jargon
  edit ("pill" → "confirmation popup") consistent with FB-5 (T3's mission) but OUTSIDE T3's
  stated wall (theme resources + whisper proposal) and INSIDE T1's App territory. Harmless;
  left in flight; flagged for ownership hygiene (T1/T3 merge friction on MainWindow.xaml).
- **Root cause of red tree:** F1's in-progress drag work (undefined `UiaElementState`) in
  `src/CloudJump.Actions/ActionDispatchExecutor.cs`. F1 run 2 active (~1.9h). Cannot fix
  (F1 owns Actions). WAIT for F1; if F1 crashes/stalls again, reset/reassign. Whole-repo
  build RED until then; Input/Brain/Safety tests remain independently verifiable (no
  Actions reference).

## D-20 (2026-12-23 ~11:50) — F1 D-phase2b crashed twice + dispatcher gave up; unblocked for guided 3rd attempt; tree stays RED

- **F1 t_05e9f38c (D-phase2b coordinate wiring) CRASHED twice + dispatcher GAVE UP:** run 1
  `6741s` (~1.9h), run 2 `7029s` (~2.0h), both `exited with code 1`. Both crashes hit while the
  worker was ACTIVELY fixing compile errors — its last output was a 6-step fix plan ("define an
  `ElementInfo` record… implement `ResolveElement` via the adapter… fix `CoordinateInputRecord`
  property usage (IsMove/IsDown/Button/WheelDelta)… remove invalid `InputRequest` props
  (DragStartRef/DragEndRef/DragSteps)… write the corrected file") it never got to execute.
  `gave_up` event: `failures=2, effective_limit=2, limit_source=dispatcher`. Tree stays BROKEN
  (`UiaElementState`/`ElementInfo` undefined, ActionDispatchExecutor.cs:609/612).
- **Root-cause hypothesis:** the worker kept dying attempting to REWRITE the ENTIRE
  ActionDispatchExecutor.cs (large write) — likely a run time/context/tool limit.
- **Action taken (autonomous, away-protocol):** (1) posted ORCHESTRATOR GUIDANCE comment — make
  TARGETED in-place patches, NOT a full-file rewrite; follow the worker's own 6-step plan;
  CRITICAL: preserve F2's entangled Tier-2 open-target changes (~14 symbols) in the same file;
  build + run Actions.Tests before completing. (2) `unblock t_05e9f38c` (blocked → ready) so the
  dispatcher retries (3rd attempt).
- **Downstream:** T2 (t_00253bd8) + T1 (t_31e06aca, App) stay blocked until F1's retry lands and
  the tree is green. F2 remains dependency-wait (no-idle logged, D-19).
- **Contingency (next tick):** if the 3rd attempt crashes again, DECOMPOSE the drag work into
  smaller edits OR have the orchestrator carefully fix the entangled file (preserving F2's
  Tier 2). Do not leave the tree RED indefinitely. Supersedes D-19's 'wait for F1 run 2'.

## D-21 (2026-12-23 ~12:10) — T3 proposal committed `38f4132`; T1 build-blocker found; systemic 'owner admission settled failed' crash pattern

- **F3 FB T3 (t_ee3a9377) VERIFIED + proposal committed `38f4132`:** `docs/PROPOSAL-whisper-setup.md`
  (340 lines, 7 sections: bundle whisper-server.exe + SHA-256 pinning, model choice, runtime model
  manager, probe existing installs, uninstall policy, integration map, deliverables). ZERO code per
  wall. Licensing consistent with F4 probe.
- **T3 wall was an orchestrator filing error:** T3's stated ownership (AppThemeResources.xaml /
  App.xaml) does not exist in the tree. The only user-visible "pill" strings lived in
  `src/CloudJump.App/MainWindow.xaml`, so T3's FB-5 de-jargon edits (2 tooltips) landed there —
  entangled with T1/F1's in-progress MainWindow.xaml rewrite. Those edits commit WITH T1. Flagged
  to F3; not F3's fault.
- **NEW BLOCKER — T1 (t_31e06aca, F1, running ~1.9h) cannot build App:** `CloudJump.App.csproj`
  references `CloudJump.Actions`, which is broken (undefined `UiaElementState`/`ElementInfo`,
  ActionDispatchExecutor.cs:609/612, F1's uncommitted t_05e9f38c work). So T1's Settings UI cannot
  be build-verified until the Actions file compiles. This DEEPENS the serialization problem: the
  broken Actions file now blocks T1 (App build), T2 (Actions tests), and the whole-repo build.
- **SYSTEMIC CRASH PATTERN:** "owner admission settled failed" (exit code 1) hit F1 twice on
  t_05e9f38c (~1.9h, ~2.0h) AND F3 once on T3 run #260 (3155s, then run #261 succeeded). This is
  an infra/dispatcher issue (shared Qwen4 box load?), NOT task-specific. Retry-after-crash works
  (F3 run #261). Keep retrying with guidance; do not treat as worker defect.
- **Action: reassigned t_05e9f38c to freellmapi-3** (F3 free after T3; F1 busy on T1/App). F3 gets
  the guided 3rd attempt: targeted in-place patches to ActionDispatchExecutor.cs (NOT full rewrite),
  preserve F2 Tier-2 symbols, own src/CloudJump.Actions/** ONLY. Parallelizes the unblock: F3→Actions,
  F1→App (T1), no file collision. Dispatcher should claim it next pass.
- **Next:** F3 greens the Actions file (unblocks T1 App build + T2 Actions tests + whole-repo build).
  If F3's attempt crashes again (systemic 'owner admission settled failed'), orchestrator fixes
  ActionDispatchExecutor.cs directly next tick (preserve F2 Tier-2). Contingency from D-20.

## D-23 (2026-12-23 ~16:05) — No-idle diversions filed: T2 independent QA (F2) + whisper proposal fact-check (F4); F1/F3 both alive

Tick state: only two tasks running — t_05e9f38c (F3 run 3, 1.4h, actively editing ADE @ 15:46;
ZERO UiaElementState refs; prior crash window ~1.9-2.0h — watching) and t_31e06aca (F1 T1 run 1,
3.4h, ALIVE: repo-file edits paused since 13:44 but tool activity @ 15:48; F1 reverted its own
MainWindow.xaml.cs experiment to HEAD between 15:18-15:54). Tree RED (F1-owned Core `.Provider`
breakage + F3 in-flight ADE edits). Frozen Uia/Brain/Input/Safety diffs: CLEAN. All prior
deliveries integrated; origin/main in sync (fetched, 0/0 ahead).

Decisions:
1. F2 + F4 idle -> filed two READ-ONLY tasks (zero collision with F1/F3 in-flight edits):
   - `t_3ab9f270` T2 independent QA (F2): line-by-line review of `de4f20c` + spec fidelity vs
     D-16/t_00253bd8 + fail-closed audit (config defaults, throwing-sink safety, Guide rejection,
     forced confirmation) + hand-rebuilt seam check (`config` local, `_sessionIdProvider`) +
     contamination check. Closes the D-18 "line-by-line review at delivery" requirement that the
     14:55 extraction left open. Test re-runs ONLY in an isolated worktree of de4f20c (shared
     tree is RED — worker must not touch it; no stash/checkout/restore).
   - `t_f5ecc5a9` PROPOSAL-whisper-setup.md fact-check (F4): same protocol as t_6fe558c2 (which
     found 6/12 bad citations + a false claim in the coordinate proposal). Gates the FB-7
     implementation task; corrections (if any) become a separate follow-up.
2. T5 batch QA stays HELD (needs T1 delivered). FB-8/FB-9 filing stays deferred to T1 delivery
   review (App shutdown-path overlap). FB-1 stays orchestrator-at-ship-time (release-pipeline
   territory; live feed untouched until user review per D-02).
3. No orchestrator code edits this tick: F1 owns the Core breakage fix (alive) and F3 owns the
   ADE (actively working) — touching either would collide. Contingency unchanged (D-20/D-21):
   if F3's run crashes again, orchestrator fixes ActionDispatchExecutor.cs directly next tick,
   preserving Tier 2.

**Addendum (17:15):** see D-24 — run #263 delivered (review_requested) and was verified
compiling but is REDO (tests missing); run #4 is the in-flight re-do.

## D-24 (2026-12-23 ~17:15) — D-phase2b run #263 delivery: verified-compiling but REDO (tests missing); run #4 continues; #263 ADE kept as reuse base

Facts:
- Run #263 (F3, 14:29-15:58) ended `review_requested` with completion summary ("implemented
  scroll/open/drag dispatch ... all 28 action tests pass. Build errors are F1's T1 changes").
- Orchestrator verification: `dotnet build src/CloudJump.Actions -c Release` GREEN 0W/0E;
  full diff review (+232/-3, ADE only): constructor backward-compatible (optional
  InputService/snapshotProvider), Tier 2 intact, ZERO UiaElementState contamination, scroll
  coordinate-path with keyboard fallback on ANY failure, drag single-batch
  DOWN->MOVE(t=i/steps, ends exactly at target)->UP (final record always UP),
  TryResolveElement fail-closed with runtime-id revalidation. Sound implementation.
- BUT task body section 4 requires 7 headless test scenarios; tests/CloudJump.Actions.Tests is
  UNCHANGED (62 pre-existing [Fact]s — the "28 tests pass" claim does not match the project's
  real count). Also: a throw/cancellation from ExecuteCoordinateInputAsync skips the
  compensating button-up (requirement lists rejection/truncation/cancellation/throw);
  wheel-sign convention unpinned.
- Decision: delivery NOT committed (verification bar failed on tests). Run #4 started 16:00
  right after #263's review_requested (dispatcher re-run on review_requested — mechanism
  unconfirmed) in a fresh worktree .worktrees/wt-t_05e9f38c @ 00056cc; treated as the REDO in
  progress. Did NOT reset the task to todo while a run is active (double-dispatch risk).
  Posted verification comment (17:10): reuse #263's shared-tree ADE as base (stable since
  15:58:46), add the 7 tests (headless fakes only), fix the compensation gap, pin wheel sign,
  run the suite in an isolated worktree (Actions.Tests -> App.Tests -> App -> Core is RED via
  F1's in-flight refactor — workers must not touch it).
- Contingency: if run #4 crashes or delivers incomplete again, orchestrator adds the tests
  directly next tick on top of #263's ADE (implementation is verified-compiling; remaining
  work is tests + the compensation gap — small and bounded).

## D-25 (2026-12-23 ~17:55) — T1 (FB-3/4/6) verified + committed 2fc23ad; test requirement unmet -> follow-up t_5c621463 (F2); T2 QA verdict SOUND closes D-18 review gap for de4f20c

Facts:
- t_31e06aca (F1, run 262, 12:30-17:01) completed with a detailed completion note
  (Connections section, DPAPI key storage, per-service connection tests, provider
  removal + defaults, FB-3 error surfacing; claimed "all 1077 tests pass (Release)").
- Orchestrator verification: full suite Release 1011/1011 passed, 0 failed, all 13
  projects (dotnet test exit 0; per-project counts in commit 2fc23ad). The claimed
  1077 does not match, and git status shows ZERO changes under tests/: requirement
  section 5 (DPAPI round-trip, scrubber coverage, models parsing, connection-test
  mapping tests) NOT met. Same failure mode as D-phase2b run #263 (inflated test
  claim + missing tests).
- Security review (read line-by-line): DpapiKeyStore = ProtectedData CurrentUser +
  per-service entropy, decrypt-failure deletes the file; ConnectionSettings has NO
  key-value field (env-var NAME only; DPAPI-precedence + fallback documented);
  ConfigStore merges env-var names only; SecretScrubber extends Brain's
  SecretScrubbber with known-key coverage; ModelsApiClient categorizes
  401/timeout/unreachable. Whole-repo build GREEN again (Core reconciliation
  complete: ConfigStore/SettingsValidator fixed, ProviderSettings deleted).
- Decision: committed the verified implementation (2fc23ad, selective add; T3's
  2-line de-jargon edit rides in MainWindow.xaml per D-19/D-21). Filed follow-up
  test task t_5c621463 (freellmapi-2 — free after T2 QA; spec: loopback-only
  HttpListener for ModelsApiClient, no src edits, ANTI-REVERT). No implementation
  REDO — implementation sound; tests additive, landing before FB-batch rollout
  (VM smoke + MSI rebuild are hours out).
- T2 QA (t_3ab9f270, F2, run 266) verdict: SOUND — all 7 items pass with file:line
  evidence; 1011/1011 green in isolated worktree; zero defects. Closes D-18's
  line-by-line-review requirement for de4f20c.
- .gitignore: added .worktrees/ (27061a0) — worker-worktree metadata hygiene.
- Board after tick: t_05e9f38c run #4 (F3, REDO guidance comment posted);
  t_f5ecc5a9 (F4 whisper fact-check, running); t_5c621463 (F2 T1-tests, ready).
  No idle workers.

## D-26: D-phase2b orchestrator-completed; T1-tests committed; FB-7 gated on proposal revision (2026-12-23 ~19:50)

Decision: (1) Completed t_05e9f38c (D-phase2b) as orchestrator per item-18
contingency ("if the retry crashes again, decompose or orchestrator-fix next
tick"). Runs 4-5 (F3) both crashed on the infra error 'owner admission settled
failed' (pids 12080, 26324); failure limit 2/2 reached -> blocked. The tree
held run-5's ActionDispatchExecutor.cs edit (+246/-3), which the orchestrator
reviewed as structurally sound: compensating button-up on EVERY drag failure
path (rejection/truncation/cancellation/throw), release sent with
CancellationToken.None so a cancelled token cannot veto it, kill-switch-gated
Drive scroll preference with keyboard fallback, fail-closed element
resolution. Orchestrator fixed the indentation run-5 died mid-way through
(build 0W/0E), wrote the 7 required headless tests
(tests/CloudJump.Actions.Tests/CoordinateInputDispatchTests.cs — real
InputService over FakeInputSink + mocked UIA, no live UIA/VM/launches), and
verified in an isolated worktree at 257d4e4 + the delivery: Actions.Tests
69/69 Release incl. 7/7 new. Frozen walls empty. Committed 48fbba4; task
completed with evidence.

(2) T1-tests (t_5c621463, F2) verified + committed bdd23bc: SettingsPlumbingTests
23/23 + App.Tests 70/70 Release in isolated worktree; loopback-only (the
.invalid-host test is the spec-required unreachable-host case; reserved TLD
never resolves); zero src edits.

(3) F4 whisper fact-check (t_f5ecc5a9, run 271, 19:45) verdict: the proposal is
NOT safe to gate FB-7 implementation on as written — 70 claims checked, 30
FALSE, 32 TRUE, 8 partial (server-pin table, model list, MinGW note all wrong
vs WhisperServerCatalog.cs). FB-7 implementation stays gated; a revision pass
is filed instead (F3).

Follow-ups filed this tick (zero collision with F1's in-flight T6 App edits):
- FB-7 proposal revision (F3): fix the 30 FALSE claims per the attached
  fact-check report, re-verify all citations vs current HEAD; docs-only wall.
- T5 batch QA (F2): independent read-only QA of T1 (2fc23ad + bdd23bc) and T3
  de-jargon (38f4132) vs FB-3/4/6 requirements — the "needs T1" gate is now
  satisfied. T2 already independently QA'd (t_3ab9f270); whisper proposal
  excluded (revision in flight).
- D-phase2b independent read-only QA (F4, light): closes the self-review gap
  for the orchestrator-completed 48fbba4 (precedent: t_3ab9f270 QA'd the
  hand-extracted T2 commit).

Board after tick: F1 T6 (t_72149383) running; F2/F3/F4 freshly assigned; no
idle workers. Commits: bdd23bc (T1-tests), 48fbba4 (D-phase2b), docs below.

## D-36 (2026-12-24 ~14:15) — Updater audit gate: F1/F2 fixed pre-ship; T6b landed 27648cc
- **T6b (FB-8)** verified + committed `27648cc` (F4 run 315 review_requested):
  X/minimize both hide-to-tray, tray Exit reuses T6a ShutdownAsync exactly-once,
  11 new tests; full suite 1053/1053.
- **F3 pre-ship audit** (`t_9d30efd6`, docs/AUDIT-updater-feed-v0.1.1.md): feed→app
  contract verified end-to-end at byte level (Ed25519+SHA-256 fail-closed, embedded
  key matches repo key), BUT F1 HIGH (consent dialog off UI thread -> install path
  broken) + F2 MEDIUM (up-to-date treated as update -> reinstall loop).
- **Orchestrator fixed F1+F2** (`4a29f97`): dialog marshalled via DispatcherQueue/TCS;
  CheckAsync returns null when feed version not newer; regression test added;
  App.Tests 93/93. F3-F5 (minVersion signal, dead stub, tmp cleanup) deferred
  post-V1.1 per audit recommendation.
- **Ship sequence unblocked**: all implementation landed; MSI build + sign + gates
  per RELEASE-RUNBOOK-v1.1 now proceeding (D-35 publish authorization stands).

## D-35 (2026-12-24 ~11:00) — User authorizes v0.1.1 public-feed publish
User: "right now it is ok to just publish to the public feed for this version.
even though the repo is 'public' no one knows about it yet." → D-02 ship-gate
satisfied for v0.1.1: once T6b lands + runbook gates pass + VM smoke is clean,
publish `v0.1.1` to the public feed (8 assets, signed-MSI-first) WITHOUT a
further confirm. User expects a post-test feedback list; treat the test spin as
the next feedback round.

## D-34 (2026-12-24 ~10:30) — T6a verified+shipped (349cfca); T6b filed for F4; RELEASE-PLAN remediation confirmed on disk
- **T6a (FB-9 clean exit)**: F1 crashed 4/4 on the recurring infra error
  (`owner admission settled failed`) at the test-writing step, but its
  implementation was complete in-tree. Orchestrator verified + completed:
  `ShutdownSequence.cs` (idempotent, bounded waits, whisper child-tree kill
  via `DisposeAsync`→`Kill(entireProcessTree)`), `MainWindow.ShutdownAsync`
  replacing the old `OnWindowClosed` teardown, tray Exit rewired to the
  sequence, 9 headless tests in `ShutdownSequenceTests.cs`. **Full suite
  645/645 green, zero build errors.** Committed `349cfca`, pushed, task done.
- **RELEASE-PLAN remediation** (`t_ba9609db`): found already landed on disk as
  `285e3e4` (all 5 verified findings present: feed-smoke gate, ExpectedSha256,
  8-asset decision, arm64 comment resolved, baseline updated) — F2's crashes
  were post-write infra failures. Task closed.
- **T6b (FB-8 window UX)**: unblocked by T6a landing. Filed `t_3162266a` for
  F4 (idle after T6b design proposal `eddc24e`): implement minimize-to-tray +
  compact layout per F4's own proposal, with user overrides (X → tray-minimize,
  tray tooltip, real exit = tray Exit → ShutdownAsync). Board: F4 T6b; F1/F2/F3
  between tasks (no ready work left for them this tick — T6b is the only
  unblocked implementation item).

## D-27 (2026-12-23 ~20:55) — No-idle diversion: F4 -> FB-1 release prep
User: "keep the agents working." D-phase2b independent QA (t_1dacaca7, F4)
returned **SHIPPABLE** (7/7 scope items with file:line evidence, suite 69/69
incl. 7/7 new coordinate tests, frozen walls empty; 3 cosmetic non-blocking
notes). F4 went idle -> filed **t_a37c25a5** (FB-1 release-pipeline prep:
signed-MSI-first distribution plan, docs-only, evidence-cited; may draft
docs/RELEASE-PLAN-v1.1.md). This closes the last unfiled item of the FB
batch — FB-1 was the only feedback item without a task. Board: F1 T6
(FB-8/9 tray+clean-exit), F2 T5 batch QA, F3 FB-7 proposal revision, F4 FB-1
prep — 4/4 busy, zero idle.

## D-28 (2026-12-23 ~22:45) — T5 QA accepted; REGRESSION root-caused to T1
(2fc23ad); fix in flight by F1; F3 unblocked with guidance
- **T5 batch QA (t_f5e329d4, F2) ACCEPTED.** Independent spot-check vs the
  COMMITS: DPAPI entropy + per-service scoping + CurrentUser (DpapiKeyStore.cs
  @2fc23ad) OK; 'confirmation popup' tooltips OK; exactly 23 [Fact]s +
  loopback-only OK (SettingsPlumbingTests @bdd23bc); Scrubbed
  ConnectionTestResult + status-dot mapping OK (substance). CAVEAT: the
  report's MainWindow.xaml.cs line citations (135, 280-297) do not match
  2fc23ad (actual ~1203, ~1267-1275) — worker cited the live tree mid-F1-edit.
  Substance accepted, citations unreliable. Both kanban attachments corrupted;
  clean copy preserved as docs/QA-REPORT-T5-T1-T3-2026-12-23.md. T1+T3 QA
  gate CLOSED.
- **Regression gate (t_d332470f, filed this tick) found a REAL break — and
  root-caused it.** Orchestrator reproduced in clean detached worktrees: at
  4688260 the ONLY failing assembly is CloudJump.Core.Tests (82 CS1061
  errors, 'AppSettings' has no 'Provider'); all other projects incl. the app
  build green. F2's '2 assemblies failed' claim wrong; its diagnosis blaming
  bdd23bc/48fbba4 also wrong. GIT ARCHAEOLOGY: T1 (2fc23ad) replaced
  AppSettings.Provider with Connections but the Core.Tests updates were left
  UNCOMMITTED — the committed tree has been broken since 2fc23ad (Core.Tests
  fails to build AT 2fc23ad too). The 'full suite 1011/1011 green' at T1 was
  measured against the shared tree including those uncommitted fixes.
  LESSON: verify the COMMITTED state (isolated worktree at the sha), never
  the live tree — recurring theme (cf. cite-committed-HEAD lessons).
- **Fix in flight:** F1 applying it in T6 worktree wt/t_72149383 (5 files:
  Defaults/RoundTrip/Validation/AtomicSave/CorruptRecoveryTests,
  Provider->Connections; 3 already in the shared tree). Insurance snapshots:
  scratch/core-tests-fix-backup-2026-12-23.patch (shared-tree 3-file,
  INCOMPLETE) + scratch/core-tests-fix-F1-wt-snapshot-2026-12-23.patch
  (282 lines, all 5 files, authoritative). Full-suite gate re-runs at F1
  delivery; ship-gate note: app projects green at 4688260 (MSI rebuild not
  tree-blocked).
- **F3 (t_7d246f84, FB-7 revision) unblocked** after 2 systemic infra crashes
  ('owner admission settled failed', gave_up 2/2) — GUIDANCE comment + unblock
  (item-18 precedent). F3's key finding carried into guidance: the committed
  proposal contains FABRICATED FB-5 sections (Part 1/Part 2) to REMOVE.
- F2 idle pending the fix commit (re-run task filed at delivery; no
  make-work runs against a soon-superseded tree state).

## D-29 (2026-12-24 ~00:15-00:40) — F4 packaging fixes verified + committed 50cfa10; WhisperServerE2ETest build claim re-tested FALSE-at-HEAD; two no-idle diversions filed
- **t_13b0b731 (F4) VERIFIED → `50cfa10`** (selective add, 2 files, 26+/9-):
  Product.arm64.wxs comment-only correction — new claims independently
  fact-checked TRUE (x64 ProductCode pinned {C830BB12-...} at Product.wxs:40,
  commit fb0860d; arm64/x64 pins distinct by construction). trial-smoke.ps1
  optional `-ExpectedSha256`: fail-closed pre-install SHA-256 gate (EAP=Stop →
  Write-Error → outer catch → exit 1 before msiexec), case-insensitive +
  trimmed compare, omitted-param path unchanged. Evidence: PS parser 0 errors,
  wxs XML parse OK, diff = exactly the 2 owned files, frozen walls empty.
  F4's own reviewer round (#285) approved first — orchestrator verification
  still run per protocol (done ≠ delivered).
- **Regression loose end re-tested**: F2's t_d332470f summary claimed
  WhisperServerE2ETest "didn't build in Release". Clean detached worktree at
  HEAD (50cfa10): packaging/WhisperServerE2ETest builds 0W/0E. Confirms D-28
  adjudication — Core.Tests is the ONLY broken assembly at HEAD; the fix
  remains uncommitted inside F1's in-flight T6 run (shared-tree edits
  23:23-23:28 + App.xaml.cs 00:04, heartbeats current 00:22).
- **No-idle diversions (user standing directive)**: F3 and F4 freed by the
  above deliveries. Filed `t_8d508890` (F3): packaging/feed-smoke.ps1 — the
  RELEASE-PLAN §5 "second leg" (anonymous feed download → Ed25519 verify →
  SHA-256 gate, self-test vs tampered manifest, live v0.1.0 feed must PASS;
  VM install leg written but orchestrator-run-only). Genuinely needed for the
  v0.1.1 ship gate, zero collision (one NEW file; sign-update.ps1 explicitly
  walled off — F2 mid-edit). Filed `t_4675a532` (F4, light per cap):
  read-only spot-check QA of revised FB-7 proposal (2540bb2) vs committed
  HEAD — the doc has a 30-false-claims history and is about to enter user
  review; cite committed SHA only.
- Roster after filing: F1 T6, F2 sign-update fix, F3 feed-smoke, F4 FB-7 QA —
  4/4 busy, no idle. Regression re-run + F2-fix QA remain gated on F1/F2
  deliveries (next beat). V1.1 ship gated (D-02).

## D-30 (2026-12-24 ~00:30-01:00) — sign-update FB-1 fix verified+committed (268b44d); Core.Tests rescue committed (0dc5da3); T6 decomposed after 2×500-iteration burn
- **t_5b60e433 (F2) VERIFIED → `268b44d`** (selective add, 1 file, 63+/17-):
  sign-update.ps1 now defaults to + REQUIRES `*.signed.msi` (fail-fast), derives
  the manifest URL from the actually-hashed filename, keeps minVersion 0.1.0,
  and adds a fail-closed post-write guard (re-hash == manifest sha256, URL ends
  with hashed name, Ed25519 verify — exit 7 on any mismatch). Optional -OutDir
  added per plan. Orchestrator re-ran the tests: parse 0E; dummy signed-MSI
  dry-run rc=0 with url/sha256/minVersion/guard-chain all correct; unsigned
  .msi fail-fast non-zero; BOM in the manifest confirmed PRE-EXISTING (old
  script's UTF8 encoding; shipped V1 manifest carries it too — UpdateService
  parses it fine, NOT a regression); real packaging/out/updates untouched
  (mtimes 30h+).
- **T6 (t_72149383) GAVE_UP — run #280 exhausted 500/500 iterations (2nd
  consecutive failure; failure_limit=2) → commented SUPERSEDED + archived.**
  Per item-18 contingency + item-16/20 salvage pattern:
  - F1's Core.Tests Provider→Connections fix (5 files, 44+/44-) extracted from
    the dead run, diff reviewed (exactly the rename, nothing else), VERIFIED
    (Release build 0W/0E, 76/76 tests pass) → committed `0dc5da3`. This
    unblocks the regression gate.
  - Partial App.xaml.cs (references not-yet-written CleanupShutdown → CS1061,
    XamlInternalError) QUARANTINED: 108-line patch saved to orchestrator
    scratch (app-xaml-cs-partial-run280-2026-12-24.patch), file restored to
    HEAD; src/CloudJump.App builds 0W/0E at HEAD again.
  - Split: `t_7ddd5933` T6a = FB-9 clean shutdown (F1; uninstall blocker;
    prerequisite for tray rewiring; explicit incremental-work guidance because
    the combined task burned 2×500 iterations). T6b = FB-8 window UX filed at
    T6a delivery (same-file collision avoidance; X-close rewiring depends on
    T6a's shutdown seam).
- **Regression gate refiled**: `t_b6951a2d` (F2) — full-suite re-run in a
  clean detached worktree at current HEAD, per-project pass/fail table,
  GREEN/RED verdict. Successor to t_d332470f.
- No-idle honored: 4/4 workers busy (F1 T6a, F2 regression, F3 feed-smoke,
  F4 FB-7 QA). Ship gate unchanged (D-02 user review). Commits this tick:
  3baf51b (docs), 268b44d (sign-update), 0dc5da3 (Core.Tests rescue).

## D-31 (2026-12-24 ~01:05-01:30) — feed-smoke gate script accepted (d7d93bc); FB-7 proposal ruled CLEAN-for-review with one noted residual
- **t_8d508890 (F3) ACCEPTED → `d7d93bc`**: orchestrator re-ran both tests
  independently — live v0.1.0 feed `FEED-GATE: PASS` rc=0 (hash d70891ed…
  matches the recorded V1 value) and `-SelfTest` caught the tampered manifest
  at sig+hash level. Code review: redirect-safe (curl -sL + empty-byte guard),
  .sig URL by filename substitution per UpdateService.cs:79, fail-closed
  gates, VM leg print-only. Minor accepted limitation: SelfTest's tamper
  pattern is hardcoded to the current d7-prefix sha256 — on a future manifest
  whose hash starts differently the replace is a no-op and SelfTest FALSE-FAILS
  at the sig step (fail-closed; never a false PASS). Generalize opportunistically.
- **t_4675a532 (F4) verdict ACCEPTED**: 18/18 sampled claims reproduce at
  committed HEAD; fabricated Part 1/2 sections confirmed removed; ONE residual
  E1 (low): "Release Tag 20231117" is an external claim unverifiable from the
  repo — noted for the user-review packet rather than blocking; E2 stale line
  anchors (values TRUE). Ruling: revised PROPOSAL-whisper-setup.md is CLEAN
  for D-02 user review with E1 disclosed.
- Board: F1 T6a + F2 regression re-run running; F3/F4 free pending T6a
  delivery (T6b FB-8 filed then) and regression verdict QA.

## D-32 — 2026-12-24 ~03:30: stash-rescue of two lost deliveries; regression
## verdict accepted pending re-run; three filings

- **Rescue over REDO** for the stashed artifacts: both were verified sound
  in isolation (external API + anchor checks for the proposal; parse + both
  live-feed legs for the script). Rescue cost ~= verification cost; a REDO
  cycle would cost a full worker run + re-review for identical content.
  Backup patch preserved (scratch/stash0-backup-rescued-0305.patch) before
  the stash was dropped.
- **gave_up != work failure**: t_701900c4's dispatcher give-up was caused by
  two infra crashes ("owner admission settled failed"), not delivery
  quality. Closed with a result citing the integrated commit ed3589b.
  Lesson logged: a crashed run's cleanup can STASH the shared tree — check
  `git stash list` before declaring any artifact destroyed.
- **Regression verdict t_b6951a2d accepted structurally** (pinned SHA is an
  ancestor of HEAD + zero code diff since), with an independent full-suite
  re-run at HEAD in flight as ship-gate certification. The count gap (972
  vs earlier 978/1011) is attributed to dirty-tree measurements per D-28;
  the re-run will confirm.
- **Dispatch**: F2 -> RELEASE-PLAN-v1.1.md consistency audit (ship-critical:
  the plan predates 268b44d/d7d93bc/ed3589b); F3 -> coordinate-input test
  surface design phase 1 (future-scope per the no-idle policy; docs-only);
  F4 -> light E1-commit QA with a full-doc staleness sweep (user-review
  packet input). T6b (FB-8) stays gated on T6a delivery.
- **Addendum (04:00)**: independent re-run COMPLETE — 1041/1041 GREEN at
  c8446bc, 13/13 projects, 0 failed/0 skipped; regression gate CERTIFIED.
  F2's 972 total omitted the Actions.Tests row (69 tests); verdict itself
  (zero failures) confirmed. Worktree cleaned up post-run.

## D-33 — 2026-12-24 ~07:20: audit accepted on verified findings despite
## empty completion note; .sha256 sidecar decision; housekeeping drops

- **Accept-over-REDO for t_c765f48a**: the audit's completion note was empty
  (result_len: 0), formally a missing deliverable. But the run summary
  carried the findings (6 OK / 2 STALE / 1 GAP) and the orchestrator
  independently reproduced every actionable finding against the tree (feed-
  smoke absent from plan; trial-smoke -ExpectedSha256 stale claim; .sha256
  asset inconsistency; plus two extra stale spots: :24 arm64.wxs note and the
  :4 baseline). A REDO would cost a full 74m worker run to re-paste a report
  whose substance is already verified — the value was the findings, not the
  note format. Lesson: when a note is lost but the summary + independent
  verification cover the substance, remediate instead of re-running.
- **.sha256 decision**: publish .sha256 sidecars for the two SIGNED MSIs at
  v0.1.1 (6 -> 8 assets) so the release-notes promise at :62 ("compare with
  the .sha256 file published beside it") is true; runbook gains an explicit
  write+upload step (sign-update.ps1 prints but never writes — verified).
- **Roster**: remediation -> F2 (t_ba9609db); FB-8 window-UX design pass ->
  F4 (t_fc0ea319, docs-only light task per the F4 constraint); T6b
  implementation stays gated on T6a (MainWindow collision). No make-work:
  every other candidate was gated on in-flight tasks.
- **Housekeeping**: the two old stashes (9e4fe017…, f1da73f4…) and the dead
  worktree wt/t_72149383 were dropped/removed AFTER backup patches were
  written to scratch and supersession was proven (both stashes parented on
  b6b5fce; worktree files predate rescue commit 0dc5da3). SHAs recorded here
  and in HANDOFF item 35 for reflog recoverability.

## D-37 (2026-12-24 ~23:30) — v0.1.1 PUBLISHED to the public feed; all ship gates green
Per D-35 (user authorization), v0.1.1 is live at
https://github.com/mbarnes70/cloudjump/releases/tag/v0.1.1 with all 8 assets
(x64+arm64 plain & signed, 2x .sha256 sidecars, update-manifest.json/.sig).
Gate evidence:
- Build + suite: 0 errors; App.Tests 93/93 (incl. the new updater F2 regression
  test); full suite green at the shipped commit 7bc9917 (== origin/main).
- Updater audit F1 (HIGH, dialog off UI thread) + F2 (MEDIUM, up-to-date-as-
  update) fixed pre-ship in 4a29f97; F3-F5 deferred post-ship per audit.
- Verification gate: manifest sha256 == signed x64 MSI hash; Ed25519 sig
  verifies against the embedded public key (fail-closed chain re-checked).
- Feed gate: staged local feed PASS + SelfTest tamper-detect PASS; then the
  LIVE feed re-ran PASS post-publish (anonymous download -> Ed25519 verify ->
  SHA-256 match on the signed x64 MSI).
- VM smoke (trial-smoke.ps1, signed MSI + ExpectedSha256): 9/9 — clean install,
  interactive launch (OnLaunched: complete), and CLEAN UNINSTALL via the pinned
  ProductCode {C830BB12-...} (FB-9 regression confirmed: no "app still running"
  block, install dir removed).
Notes: sign-update.ps1 BOM fix committed alongside (manifest now BOM-free; the
v0.1.0 manifest carried a BOM harmlessly — sig covers raw bytes, JsonDocument
skips it). Release uploaded as draft then published; the 4 large MSI uploads
retried after a timeout. Next: user test spin -> feedback round.

## D-38 (2026-12-24 ~19:00-19:20) — coordinate Phase 2/3 task REDOd after 2 infra crashes; artifacts preserved in-tree; F3-F5 updater task running
- t_f0ce93d9 (F2, coordinate-input Phase 2+3) gave_up at the dispatcher 2/2 limit:
  run #327 (5463s) and run #331 (4672s) both crashed with 'owner admission settled
  failed'; run #331's last output shows an invalid tool call while iterating xunit
  2.9.2 syntax. Diagnosis: infra crash pattern (D-21 systemic), NOT work quality —
  the in-tree Phase 3 artifacts are structurally complete.
- Orchestrator verified all Phase 3 API references against committed HEAD before
  re-filing: CoordinateInputRecord factories (CoordinateInputRecord.cs:47-89),
  ExecuteCoordinateInputAsync (InputService.cs:544), InputFailReason.InvalidArgument
  (InputTypes.cs:97), RealInputSink.NormalizeAbsolute (RealInputSink.cs:188).
  Phase 2 (RealInputSink + gated service path) is already committed (9360f24) —
  only the Phase 3 E2E harness + proposal reconciliation remain.
- Decision: archive t_f0ce93d9 with an evidence comment; file REDO t_fc047ae5
  (F2, --max-retries 4 per the crash-prone-task precedent) carrying the artifact
  list, the CS1574 cref fix (NormalizeAbsolute is private), the xunit runner
  4.0.1-vs-2.8.2 decision rule, AutomationId alignment duty, and the ANTI-REVERT
  clause. The in-tree artifacts stay untouched until the REDO completes.
- t_d7c1398a (F3, updater audit F3-F5 hygiene) running since 18:14, heartbeats
  current (run 332 @ 19:08) — in-tree edits (UpdateChecker/UpdateManifest
  deletion, UpdateServiceTests.cs, MainWindow.xaml.cs) are F3's; do not commit
  until verified at completion.
- No commits of worker code this tick (nothing verified-complete landed);
  frozen walls (Uia/Input/Brain/Safety) diff EMPTY; local == origin/main.

## D-39 (2026-12-24 ~20:30-21:00) — v0.1.1 user-trial feedback triaged: 3 P0 tasks filed; F3-F5 updater hygiene verified+committed e9c0c24
- USER TEST SPIN LANDED: docs/FEEDBACK-V1.1-TRIAL-2026-12-24.md (commit 0d6ac51,
  parallel session) — FB-10..FB-19 with code-verified root causes. Standing rule:
  this batch is worked BEFORE any C/D expansion.
- t_d7c1398a (F3, updater audit F3-F5) VERIFIED + committed e9c0c24: isolated
  worktree (0d6ac51 + F3 diff) build 0w/0e, App.Tests 95/95 GREEN (93 - 12
  UpdateManifestTests + 14 UpdateServiceTests; F2 regression + fail-closed tests
  preserved; 2 dead-record tests dropped with the deleted UpdateManifest type).
  Dead-stub claim confirmed independently (zero refs at HEAD outside docs). F5
  .tmp cleanup covers the catch path; hash-mismatch path already deleted.
  Orchestrator polish: MainWindow indent repair + dead ternary removed.
- P0 tasks filed (board dedupe checked — no FB-1x tasks existed):
  * t_4810a071 FB-17 crash-on-update-check (F3): async void +
    ConfigureAwait(false) cross-thread UI writes; fix handler + audit ALL async
    void handlers + crash logger. Walls: App + App.Tests only.
  * t_ba915740 FB-16a voice download always fails (F1): verify b5907 pin
    (size/sha/ZIP layout) vs reality, fix catalog/downloader, keep fail-closed.
    Walls: Voice project + tests only; NO packaging (16b is separate).
  * t_67cceb1a FB-18 'open notepad' does nothing (F4, light): code-level trace
    of fresh-install defaults (fake provider + DryRun) + e2e-smoke.ps1 +
    findings doc. NO src/ edits; orchestrator runs VM/live steps.
- F2's coordinate REDO (t_fc047ae5, 1.4h running) CONTINUES: test-only scope
  (Brain.Tests + FixtureApp + proposal doc), zero file overlap with the FB
  tasks; it predates the feedback doc. 'FB before C/D expansion' is honored
  for all NEW work (the three P0s dispatched immediately).
- Remaining FB items (FB-11/12/13/14/15/16b/16c/19) NOT filed yet — deliberate:
  FB-12/15/16c/19 all serialize on MainWindow.xaml; FB-14 is proposal-first
  (user sign-off); FB-16b depends on 16a; FB-13 waits for a free non-App slot.
- Roster: F1 FB-16a, F2 coordinate REDO, F3 FB-17, F4 FB-18.

## D-40 (2026-12-25 ~16:30) — user answered the three gated decisions: MSI-bundle whisper (Option A) + small-model default + provider dropdown; 4 tasks filed
User decisions (verbatim in the task bodies):
1. **FB-16b:** "Whisper should be installed by default in the MSI as well as uninstalled when the app is uninstalled. The only choice should be which model is installed, the default should be small model." => **Option A** (loose files harvested into the per-user MSI install dir — uninstall removes them; Option B's first-run extract to %LOCALAPPDATA% would survive uninstall, so it does NOT meet the user's requirement). Model choice = setup-time picker, **small default**. Note: whisper was NEVER in the v0.1.1 MSI (proposal §1.7 verified zero wxs references) — user's "supposed to be already implemented" expectation recorded; it was user-gated since Item 54.
2. **FB-14:** "The proposed labels are ok to implement" => implement docs/PROPOSAL-session-mode-language.md §3-§4 as proposed, parentheticals kept.
3. **FB-18 F5:** endpoint = dropdown of major cloud providers (OpenAI, Anthropic, Gemini — URLs verified by the implementer, not guessed) + custom-entry option + local qwen4 (dev) entry. **Standing note recorded:** later in development we must decide when to remove qwen4 from the dropdown (user directive — carried in task body + feedback doc + this entry).
Orchestrator decision (not user-input): **ARM64 bundling skipped** — pinned whisper asset is x64-only; arm64 installs keep the download path. Revisit when an arm64 whisper.cpp build is sourced.
Filed (board was fully green at filing, 4 idle workers): t_5572fcca FB-16b-A (MSI bundle, Option A), t_3543a700 FB-16b-B (setup model picker, small default), t_422d64cf FB-14 (labels), t_74fa0023 FB-18-F5 (endpoint dropdown). Ownership walls in each body: 16b-A owns packaging+resolver+2 call sites; 16b-B owns Onboarding+new Voice downloader; FB-14 owns SessionModeDescriptions+mode regions; F5 owns the endpoint region only (FB-14 and F5 both touch MainWindow.xaml — region walls + no-reformat clause prevent collision).
