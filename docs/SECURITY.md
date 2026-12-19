# CloudJump — Security

CloudJump can control your machine on your behalf. That power is bounded by a
deliberate safety system; this document describes the model and the known
gaps.

## Threat model

The agent can read the screen and synthesize input. The risks this creates:

- **Unintended actions** — the planner misreads a screen and types/clicks the
  wrong thing.
- **Over-reach** — the agent acts outside the task the user intended.
- **Data exposure** — screen content or audio leaves the machine.

## Safety mechanisms (current build)

- **Dry-run default** — plans are replayed without executing; real action is
  opt-in per run.
- **Safety gate** — every action is checked against the safety service before
  execution; the planner's output is schema-checked, not executed raw.
- **Kill switch** — Escape twice stops everything instantly, including
  releasing held input. Verified live.
- **Confirmation pills** — actions flagged risky require explicit user
  confirmation before execution.
- **Capture exclusions** — windows/apps can be excluded from capture; the
  exclusion list has a hard-reject floor (the app's own windows cannot be
  un-excluded by configuration).
- **Local-only surfaces** — the brain control channel is a WebSocket bound to
  127.0.0.1:8767 only; the STT server is loopback-only with redirects and
  proxy disabled at the HTTP client level.

## Input validation

- Planner output is parsed against strict JSON schemas; malformed or
  out-of-schema answers are rejected, not coerced.
- Element references are re-validated against the live UIA tree before an
  action fires (stale references are refused).
- The decider answers bounded questions only (bool + confidence + capped
  reason) — there is no room for open-ended generation to drive actions.

## Known gaps (honest)

- **Pre-release**: no signed builds, no code signing, packaging in progress.
- No sandboxing of the planner model beyond schema checks — a compromised or
  confused planner is still bounded by the safety gate, but the gate itself
  is not formally verified.
- No audit log of executed actions beyond the session's own event stream
  (planned for a later phase).

## Reporting vulnerabilities

Contact: TBD — the project is pre-release and has no security mailing list
yet. Please open an issue on the repository once one is published.