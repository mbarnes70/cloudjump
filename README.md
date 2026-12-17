# CloudJump

A native Windows voice-and-screen computer-use agent — clean-room built,
model-agnostic, Qwen4-first. Inspired by OpenAI Skydive and Freefall;
contains no code from either.

**Status:** design phase. See [docs/DESIGN.md](docs/DESIGN.md) for the full
design document (architecture, phases, feasibility verdict).

**Versioning:** v0.50 = full spec minus MCP; v1.0 = MCP fully functional.

## What it will do

- Hold Ctrl+Space, talk or type ("find the display settings and turn off
  HDR"), and the agent clicks, types and navigates your apps for you.
- Runs on **any** OpenAI-compatible model — reference deployment: a local
  Qwen4-35B on the LAN, with local whisper.cpp speech-to-text, so nothing
  leaves your network.
- Windows 11 native: tray app, on-screen companion, task panel, dry-run /
  background / drive / guide modes, confirmations before risky actions,
  Esc-twice kill switch.

## Repository layout (planned)

```
docs/            design document and specs
src/CloudJump.App     WinUI 3 tray app, overlay, task panel
src/CloudJump.Brain   planner loop, providers, safety gate, decider
src/CloudJump.Protocol wire schema (JSON Schema) + validators
tests/           offline unit + protocol tests, fixture app
```

## License

Apache 2.0 (proposed). See DESIGN.md §12 for the clean-room statement and
third-party attributions.