# CloudJump — Agent Working Agreement (Conventions)

CloudJump is a native Windows voice+screen computer-use agent (C#/.NET 10, WinUI 3,
model-agnostic, Qwen4-first). Design doc: `docs/DESIGN.md` — read the section referenced
by your task before implementing. License: Apache 2.0. Clean-room: no Freefall/Skydive
code, designs only.

## Team & task flow
- **local-model---boss** = orchestrator: assigns work, reviews everything, runs all git,
  owns safety-critical code and everything not listed in the ownership table.
- **freellmapi-1 / -2 / -3** = implementation workers (quota-backed, auto:smart).
  **freellmapi-4** = Qwen4 LAN coder (direct pin). **freellmapi-5** = qwen2.5 LAN
  drafter — PARKED for one-shot drafting tasks only (no tool-loop tasks; the 3B
  model cannot reliably drive the kanban protocol).
- Tasks arrive via the kanban board `cloudjump`: `hermes kanban list`,
  `hermes kanban show <id>`.
- Flow: read task → implement in your directories → verify by ACTUALLY RUNNING builds and
  tests → `hermes kanban request-review` → orchestrator verifies, then completes or sends
  changes back. If stuck: `hermes kanban block` + a comment stating exactly what is missing.
- ALWAYS finish with a terminal kanban tool call (`kanban_request_review`,
  `kanban_complete`, or `kanban_block`). A run that exits without one counts as failed.

## Directory ownership (hard boundary — do not violate)
| Path | Owner |
|---|---|
| `src/CloudJump.App/` (general) | freellmapi-1 |
| `src/CloudJump.App/Overlay/` | scoped by task (P2-12: freellmapi-1) |
| `src/CloudJump.App/Onboarding/` | scoped by task (P2-11: freellmapi-2) |
| `src/CloudJump.InstantCmds/`, `tests/CloudJump.InstantCmds.Tests/` | freellmapi-1 |
| `src/CloudJump.Uia/`, `tests/CloudJump.Uia.Tests/` | freellmapi-1 |
| `src/CloudJump.Protocol/`, `tests/CloudJump.Protocol.Tests/` | freellmapi-2 |
| `src/CloudJump.Capture/`, `tests/CloudJump.Capture.Tests/` | freellmapi-2 |
| `src/CloudJump.Input/`, `tests/CloudJump.Input.Tests/` | freellmapi-2 |
| `src/CloudJump.Core/`, `tests/CloudJump.Core.Tests/` | freellmapi-3 |
| `src/CloudJump.Brain/`, `tests/CloudJump.Brain.Tests/` | freellmapi-3 |
| `src/CloudJump.Voice/`, `tests/CloudJump.Voice.Tests/` | per task (P2-14: freellmapi-3, P2-15: freellmapi-2) |
| `src/CloudJump.Safety/`, `tests/CloudJump.Safety.Tests/` | orchestrator |
| `packaging/`, `scripts/` | per task (P2-13: freellmapi-4) |
| `docs/`, `.github/`, `CloudJump.slnx`, `AGENTS.md`, everything else | orchestrator only |

MainWindow.xaml/.cs is a KNOWN HOTSPOT: multiple tasks may add to it concurrently.
Additive edits only — never reformat, reorganize, or remove existing handlers.
The orchestrator reviews joint diffs at merge time.

Workers share ONE repo concurrently: never edit files outside your assigned directories,
never reorganize or reformat shared files.

## Hard rules
1. **Never run git commands** (no add/commit/branch/checkout/push...). The orchestrator
   commits everything after review.
2. Build/test ONLY your own project: `dotnet build src/<Proj>/<Proj>.csproj`,
   `dotnet test tests/<Proj>.Tests/<Proj>.Tests.csproj`. Never build or test the whole
   solution (other agents are mid-work in it).
3. Do not edit `CloudJump.slnx` — the orchestrator adds projects at merge time.
4. Report only what you actually ran and observed. Paste real command output into the
   task comment. If a build fails, paste the real error. Never fabricate results,
   line numbers, or file contents.
5. New NuGet dependencies: only where the task allows; justify each in your comment.
6. No secrets in code, tests, or comments. API keys are referenced by environment
   variable NAME only; values never live in the repo.

## Conventions
- App TFM: `net10.0-windows10.0.19041.0` (WinUI 3). Libraries and tests: `net10.0`.
- `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`.
- Tests: xunit. Unit tests make no network calls and never write to the real
  `%APPDATA%` / `%LOCALAPPDATA%` (use temp directories).
- `dotnet` SDK 10.0.405 lives at `C:\Program Files\dotnet\`. If not on PATH:
  `export PATH="$PATH:/c/Program Files/dotnet"` or use the full path.
- Standard C# naming/style; comments only where non-obvious.