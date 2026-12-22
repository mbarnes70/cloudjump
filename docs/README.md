# CloudJump

CloudJump is a native Windows 11 "computer use" agent: you speak a task, a
local speech model transcribes it, a local planner model (Qwen4, on your own
LAN server) produces a plan, and the app executes the steps against on-screen
UI elements. No cloud AI is involved — screen capture, planning, and speech
all run on machines you control.

**Status: pre-release.** Phases 0–5 delivered. x64 + ARM64 MSI installers available (see `packaging/out/`). Real desktop action execution in progress (P6-1).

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

## MCP server

The CloudJump MCP server allows external agents to control sessions through the
same safety gate as the desktop app. Run the server with:

```
dotnet run --project src/CloudJump.Mcp.Server/CloudJump.Mcp.Server.csproj
```

The server exposes these tools:

- `task.start` { taskText, mode ("dry-run"|"background") } — starts a new
  session. **Drive mode is NOT supported in v1.0** (safety boundary) — only
  dry-run and background modes are available.
- `task.status` { sessionId } — returns session state, mode, current step/turn.
- `task.stop` { sessionId } — triggers the kill-switch stop path.
- `session.list` — lists all active sessions.

All tools route through the same SafetyService composition as the desktop app,
ensuring consistent safety enforcement.

> **Execution limitation (honest note):** sessions started over MCP currently run
> with a recording (dry-run) executor — the planner produces steps and they are
> recorded to the replay log (`%LOCALAPPDATA%\CloudJump\McpReplays\<session>.jsonl`),
> but no input is injected into other applications. The full safety composition
> (SafetyService gate, kill-switch monitor, gated InputService) is wired, and real
> execution over MCP (Background mode) is the next milestone (task P6-8).

## Safety model

- **Kill switch** — press Escape twice to stop everything instantly.
- **Dry-run default** — the agent replays its plan without touching your
  machine; real action is opt-in.
- **Capture exclusions** — you can exclude windows and apps from capture.
- **Confirmation pills** — risky actions require explicit confirmation.
- **Local-only** — no network egress for capture, planning, or audio.

## Voice setup

CloudJump uses a local `whisper.cpp` server for speech-to-text.

- **Whisper model:** The app downloads the model (e.g. `ggml-small.bin`, 487 MB) automatically from a SHA-256 verified catalog on first use. No manual model download is needed.
- **`whisper-server.exe`:** The server binary is **not bundled** in the MSI, but you don't need to fetch it manually: in **Settings → Voice**, click **"Download Voice Server"**. The app downloads the pinned official [whisper.cpp release](https://github.com/ggml-org/whisper.cpp/releases), verifies its SHA-256 against a value pinned in code, and extracts `whisper-server.exe` plus the runtime DLLs it needs (`whisper.dll`, `ggml*.dll`) to:
  ```
  %LOCALAPPDATA%\CloudJump\whisper\
  ```
  No unverified binary is ever written to disk (fail-closed).
- **Custom path:** Alternatively, set `VoiceSettings.ServerExecutablePath` (Settings → Voice → Server executable path) to point at your own `whisper-server.exe` build.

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