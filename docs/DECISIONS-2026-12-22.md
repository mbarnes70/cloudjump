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

---

## P6 integration log (orchestrator, 2026-12-22 ~01:10 ET)

Overnight autonomy window (user away 6–8 h). Orchestrator verified and integrated
all P6 worker deliveries; every commit below was gated on independent verification
(worker "done" status was never accepted as evidence).

- **P6-4** (`t_5e3f3323`, F1) → committed `dff7bad`: real MCP tools
  (task.start/status/stop, session.list) behind SafetyService; Drive mode rejected
  over MCP; planner = real OpenAI-compatible endpoint via `--endpoint` with fake
  fallback. Verified: Mcp.Server.Tests 34/34, Mcp.Tests 23/23, frozen zero-diff.
  **Limitation disclosed:** sessions run `RecordingDryRunExecutor` (plan + record,
  no injection); README updated; follow-up **P6-8** (`t_eca5b32d`, F1, running)
  wires real Background execution.
- **P6-6** (`t_43989c95`, F3) → committed `a6b7c3a`: real-network E2E harness
  (download → SHA-256 → extract → `whisper-server.exe --help` smoke). Worker
  claims fully accurate; orchestrator re-ran independently (direct launch exit 0
  + harness ALL CHECKS PASSED) after hardening a latent pipe-deadlock
  (drain-first ordering) in the harness.
- **P6-7** (`t_2d3c6875`, F2) → committed `872664a`: TRIAL-GUIDE.md +
  trial-smoke.ps1 (credentials from Credential Manager, no secrets). Orchestrator
  corrected six inaccuracies before commit, most notably: "No cloud AI is involved"
  (false with a configured endpoint), Background-mode opt-in semantics (real input
  without opt-in; checkbox gates Drive only), and "model downloads automatically"
  (**false** — `ModelDownloader` has zero production call sites). The model gap is
  filed as **P6-9** (`t_f2bbcecf`, F3, running).
- **P6-3 correction (earlier):** the worker's whisper-server URL + SHA-256 were
  fabricated (dead host `releases.ggml.org`); re-pinned to the verified
  `github.com/ggml-org/whisper.cpp` tag `b5907` asset in `fd7995c`.
- **MSI** rebuilt from current source (interim): `packaging/out/CloudJump-0.1.0-x64.msi`,
  SHA-256 `0d09cef92d6cfaca435be4819ad861e1d6a833f2a97de2189edba9e23d3f594f`.
  Final rebuild required after P6-9 (changes App code).
- **Supervision:** cron job `aeac991e2bef` "CloudJump P6 watch" (20 min × 24 runs)
  with deterministic board monitor `scripts/cj-p6-monitor.sh`; its prompt encodes
  the verify-then-commit / REDO protocol and hard limits (no signing, no VM live
  runs, no freellmapi-4).

- **Final MSI (post-P6-9, ff2c182):** `packaging/out/CloudJump-0.1.0-x64.msi` rebuilt 2026-12-22 04:17 ET, exit 0; SHA-256 `d8ec29a6d14688500fd3e76aede1e9138905f84927713ae317628099cadde0fd` (unsigned — signing deferred by user).
- **Self-signed signing (2026-12-22 14:21 ET):** user authorized the test-cert path. `CloudJump-0.1.0-x64.signed.msi` (SHA-256 `5a4c98e81d16c6eca24a42dc462ef4689f873e4e4a6aa2dd92497ed14c9f49f7`) signed with `CN=CloudJump Test Signing` (thumbprint `3C272BB1...0675`); signature present + signer matches; trust-failure status expected for self-signed. Real OV/EV certs rejected as not worth the cost for a free open-source trial handoff.
