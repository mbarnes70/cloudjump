# CloudJump — Time Estimate Calibration (2026-12-19)

Original estimates: DESIGN.md §10 (phase-level, written for sequential
part-time human+agent effort). Actuals: kanban board `cloudjump` task
timestamps (created/started/completed) + orchestrator commit history.

## Method & caveat

- Recorded task time = `started_at -> completed_at` from the board DB.
- Early-task windows are inflated by fleet artifacts, not effort:
  overnight queue waits (P0 tasks, P2-14), f4's repetition-loop stall
  (P2-13: 16.1 h recorded, work finished in ~14 h), and blocking.
- The reliable calibration comes from the recent well-scoped batch
  (P2-19..P2-28, all <=300 LOC, tests-only): **0.5-1.7 h worker time
  per task**. That is the unit used to re-estimate remaining work.

## Phase estimates vs actuals

| Phase | DESIGN.md §10 estimate | Actual (wall-clock) | Actual (recorded effort) |
|---|---|---|---|
| 0 — Foundation | ~1 week | ~11 h (3 tasks parallel overnight) | ~32 h recorded (parallel window, not pure effort) |
| 1 — Dry-run brain | ~2 weeks | ~14.5 h | ~29 h across 6 tasks (2.1-7.8 h each) |
| 2 — Real actions + safety | ~2-3 weeks | core shipped 12-17..12-19 | ~10 h worker + ~8 h orchestrator glue; hardening extended by queue dry-ups |
| 3 — Voice | ~1-2 weeks | code complete ~17 h wall-clock | ~15 h recorded (incl. one overnight block); live e2e pending |
| 4 — Polish | ~2 weeks | 10 of 12 components shipped in ~2.5 days | ~34 h recorded (incl. P2-13 stall); effective ~18 h |

Takeaway: a 3-4 agent parallel fleet compresses wall-clock ~4-6x versus
the sequential part-time basis of the original estimates. Per-task, the
fleet now delivers a <=300 LOC task in 0.5-1.7 h.

## Completed-task actuals (worker time, h)

- Phase 0: P0-1 10.7, P0-2 10.7, P0-3 10.7 (parallel window artifact)
- Phase 1: P1-1 2.6, P1-2 6.5, P1-3 7.8, P1-4 2.1, P1-5 5.0 (orch), P1-6 4.9
- Phase 2: P2-1 1.6, P2-2 1.0, P2-3 1.2, P2-5 0.8, P2-6 0.9, P2-7 1.6,
  P2-8 1.7, P2-10 1.3, P2-12 7.9 (orch)
- Phase 3: P2-9 3.4, P2-14 9.2 (incl. overnight block), P2-15 2.3
- Phase 4: P2-11 7.5, P2-13 16.1 (stall; ~14 h real), P2-16 1.9, P2-17 1.5,
  P2-18 0.8, P2-19 0.9, P2-20 1.4, P2-21 0.7, P2-22 0.8, P2-23 1.1
- Hardening: P2-24 0.8, P2-25 1.7, P2-26 0.6, P2-27 0.9, P2-28 0.5

## Remaining work — UPDATED estimates (calibrated to actuals)

Worker tasks (kanban):
| Task | Scope | Updated estimate | Basis |
|---|---|---|---|
| P2-29 TimelineLog append-race fix + unskip test | small prod fix (lock/serialize append) + unskip skipped test | 0.5-1 h | P2-24/28 class of tasks ran 0.5-0.8 h |
| P2-30 UIA fault-injection tests | Uia suite is thinnest (22 tests): vanished element mid-sequence, stale handles, timeouts | 1-1.5 h | P2-26/27 ran 0.6-0.9 h; slightly larger surface |

Orchestrator-owned:
| Task | Scope | Updated estimate | Basis |
|---|---|---|---|
| Task-panel timeline UserControl wiring (XAML) | bind TimelineViewModel.Entries into the task panel | 2-3 h | voice glue (`110a7eb`) took ~3 h incl. build fixes |
| Capture app-lane wiring | Capture.Start() call sites + window-handle->bounds rect provider for PrivateModeFrameSource | 1-2 h | glue-class task, smaller surface |
| Live voice e2e (Phase 3 exit) | install whisper-server, run offline voice task end-to-end | 2-4 h AFTER install decision | first-run WinRT mic path is unverified; install ~1 h |
| Phase 2 exit live verification | background-mode e2e (Notepad/Settings) + drive-mode takeover live run vs FixtureApp | 2-3 h | live app runs are slower than test runs; memory now safe (127 MB) |
| Clean Win11 VM installer verification (Phase 4 exit) | install/uninstall/onboarding on a clean VM | 3-5 h, BLOCKED without a VM | MSI already verified on this host (dad0d4b) |
| Onboarding dry-run unassisted (Phase 4 exit) | first-run flow to dry-run with no help | 1-2 h | flow exists (`914f0ff`); needs live walkthrough |

Total remaining: ~10.5-19 h of effort (vs the original all-phases estimate
of ~8-10 weeks part-time). The binding constraints are not agent time but:
(1) whisper-server install decision (user), (2) clean VM availability,
(3) orchestrator XAML/glue throughput.