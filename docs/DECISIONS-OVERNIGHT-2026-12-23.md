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