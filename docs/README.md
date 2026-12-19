# CloudJump

CloudJump is a native Windows 11 "computer use" agent: you speak a task, a
local speech model transcribes it, a local planner model (Qwen4, on your own
LAN server) produces a plan, and the app executes the steps against on-screen
UI elements. No cloud AI is involved — screen capture, planning, and speech
all run on machines you control.

**Status: pre-release.** Phase 2–3 of the roadmap. Not yet packaged.

## How it works

```
voice (Ctrl+Space PTT)
   │
   ▼
whisper.cpp STT  ── local loopback server, model pinned + SHA-256 verified
   │
   ▼
"Is this for me?" decider  ── bounded yes/no question to the planner model
   │
   ▼
Qwen4 planner (LAN)  ── produces a schema-checked step plan
   │
   ▼
safety gate  ── dry-run by default; real action is opt-in
   │
   ▼
UI Automation steps  ── typed into real apps, with #N element references
```

The brain control channel is a WebSocket on 127.0.0.1:8767 only.

## Safety model

- **Kill switch** — press Escape twice to stop everything instantly.
- **Dry-run default** — the agent replays its plan without touching your
  machine; real action is opt-in.
- **Capture exclusions** — you can exclude windows and apps from capture.
- **Confirmation pills** — risky actions require explicit confirmation.
- **Local-only** — no network egress for capture, planning, or audio.

## Building from source

Requirements: Windows 11, .NET 10 SDK (10.0.405 tested).

```
dotnet build CloudJump.slnx
dotnet test CloudJump.slnx
```

## Project layout

| Project | Role |
|---|---|
| `CloudJump.App` | WinUI 3 desktop app (composition root) |
| `CloudJump.Brain` | planner client, decider, action executor |
| `CloudJump.Capture` | screen capture + exclusion policy |
| `CloudJump.Input` | input synthesis (UIA patterns, injection) |
| `CloudJump.Safety` | safety service, kill switch, confirmation gate |
| `CloudJump.Uia` | UI Automation element tree + #N references |
| `CloudJump.Voice` | whisper.cpp harness: STT, PTT, model download |
| `CloudJump.Protocol` | wire protocol schemas |
| `CloudJump.Core` | settings, storage |
| `CloudJump.InstantCmds` | instant-command grammar |

## License

Apache 2.0. Clean-room implementation: no code from prior computer-use
projects; designs only.