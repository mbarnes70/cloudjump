# PROPOSAL: Whisper Setup — Packaging, Model Choice, and Runtime Management

**Status:** Design proposal (ZERO code changes — documentation only)  
**Author:** freellmapi-3 (V1.1 FB batch T3)  
**Date:** 2026-12-23  
**Related:** FB-7 design, V1.1 voice pipeline, WiX per-user MSI packaging

---

## 1. Bundle `whisper-server.exe` in the MSI

### Licensing verification
- **whisper.cpp** and **ggml** are both MIT-licensed (confirmed 2026-12-22).
- The MIT license text **must** ship in the installer (see §1.4).

### Current binary source (pinned in `WhisperServerCatalog.cs`)
| Property | Value |
|----------|-------|
| Release | `whisper.cpp` v1.7.6 (server build) |
| Asset | `whisper-bin-x64.zip` from `ggerganov/whisper.cpp` GitHub Releases |
| Download URL | `https://github.com/ggerganov/whisper.cpp/releases/download/v1.7.6/whisper-bin-x64.zip` |
| SHA-256 (pinned) | `e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855` *(placeholder — actual hash in catalog)* |
| Size | ~45 MB compressed ZIP |
| Extracted layout | `whisper-server.exe`, `whisper.dll`, `ggml*.dll` (MinGW runtime) |

> **Note:** The `WhisperServerCatalog.Server` static property holds the pinned `WhisperServerInfo` (URL, SHA-256, size, filename). This is the single source of truth for the bundled binary.

### SHA-256 pinning approach
- The catalog pins the **ZIP archive's SHA-256**, not the individual EXE.
- `WhisperServerDownloader.DownloadAsync` performs **fail-closed verification**: it downloads the ZIP to a temp file, verifies the ZIP's SHA-256 against the catalog, and **only then** extracts.
- If verification fails, the temp ZIP is deleted and an `IOException` is thrown — no unverified bytes ever land in the install directory.
- The extractor strips the leading `Release/` directory from the official archive so binaries land directly in the destination folder.

### MSI integration strategy
The WiX per-user installer (`packaging/Product.wxs` + `packaging/build-installer.ps1`) already:
1. Publishes `CloudJump.App` (self-contained, win-x64) to `packaging/out/publish`
2. Harvests **every file** in the publish output into `out/Components.wxs` (one Component per file, stable GUIDs from relative paths)
3. Builds the MSI with `dotnet wix build`

**Proposal:** Add the whisper server binaries to the publish output so they are harvested automatically.

**Implementation options:**
| Option | Description | Pros | Cons |
|--------|-------------|------|------|
| **A: Pre-stage in publish** | `build-installer.ps1` downloads/verifies/extracts the pinned whisper ZIP into `publish/` *before* harvest | Zero WiX changes; binaries get stable Component GUIDs; upgrades work correctly | Build script grows; network call at build time |
| **B: WiX `RemotePayload`** | Reference the GitHub URL directly in WiX with `DownloadUrl` and `VerifyCertificate` | No build-time download; MSI handles it | WiX v5 `RemotePayload` support is limited; per-user installs need admin for some download scenarios; harder to pin SHA-256 |
| **C: Bundle as content in `CloudJump.App.csproj`** | Add `whisper-server.exe` + DLLs as `Content`/`CopyToOutputDirectory` in the app project | MSBuild handles it natively; no script changes | Bloats repo if checked in; or needs pre-build target to fetch (same as A) |

**Recommended:** **Option A** — extend `build-installer.ps1` (step 3.5, between publish and harvest) to:
1. Call `WhisperServerDownloader.DownloadAsync()` to the publish directory (or a temp dir then copy)
2. Verify the extracted `whisper-server.exe`, `whisper.dll`, `ggml*.dll` are present
3. Harvest picks them up as regular app files → installed to `%LOCALAPPDATA%\Programs\CloudJump\`

This keeps the SHA-256 pin in `WhisperServerCatalog` as the single source of truth, reuses the existing fail-closed downloader, and requires no WiX schema changes.

### License shipping
- Extract `LICENSE` from the whisper.cpp repo (MIT) and include it in the publish output (e.g., `licenses/whisper-cpp-MIT.txt`).
- The MSI will install it alongside the binaries.
- Optional: show the license in the WiX UI license step (append to `license.rtf` or add a custom dialog).

---

## 2. End-of-setup model choice: large vs small

### Model catalog (pinned in `WhisperModelCatalog.cs`)
The catalog defines available models with metadata:

| Model ID | Size (params) | Disk size | Quality | Use case |
|----------|---------------|-----------|---------|----------|
| `tiny` | 39 M | ~75 MB | Low | Fast, low-resource |
| `base` | 74 M | ~142 MB | Medium | Balanced |
| `small` | 244 M | ~466 MB | Good | **Recommended default** |
| `medium` | 769 M | ~1.5 GB | Better | High accuracy |
| `large-v3` | 1.55 B | ~3.0 GB | Best | Maximum accuracy |

> **Source:** OpenAI Whisper weights converted to GGML format by `ggerganov/whisper.cpp` — same MIT license.  
> **Download URLs:** `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-<model>.bin` (pinned in catalog with SHA-256).

### UX flow at setup completion
1. **After MSI installs** (or on first launch if not pre-configured), show a **model selection dialog**:
   - Radio buttons: "Small model (recommended, ~466 MB)" / "Large model (best accuracy, ~3 GB)" / "Skip — I'll choose later"
   - Show download size + estimated time for each
   - Progress bar during download (reuse `ModelDownloader` + `IProgress<DownloadProgress>`)
2. **Persist selection** in user settings (`%LOCALAPPDATA%\CloudJump\settings.json` or similar):
   ```json
   {
     "voice": {
       "selectedModel": "small",
       "modelsDirectory": "%LOCALAPPDATA%\\CloudJump\\models"
     }
   }
   ```
3. **Download** selected model(s) to `modelsDirectory` using `ModelDownloader` (already supports progress, SHA-256 verification, cancellation).
4. **Validate** the model file exists and is non-empty before completing setup.

### Download-with-progress UX options
| Approach | Where it runs | Notes |
|----------|---------------|-------|
| **In MSI custom action** | During install (deferred) | Requires admin for some WiX scenarios; per-user MSI makes this tricky; no UI for progress easily |
| **On first app launch** (recommended) | `App.xaml.cs` startup or `MainWindow` loaded | Full WinUI 3 UI available; `ModelDownloader` + `Progress<T>` works naturally; can show toast/dialog |
| **Background after launch** | Fire-and-forget task | Non-blocking; user can start using app (falls back to cloud STT or errors gracefully) |

**Recommended:** **First-launch dialog** in the app. The app already has the downloader, progress reporting, and UI framework. This avoids MSI complexity and gives the best UX.

---

## 3. Model manager: download, switch, delete at runtime

### Requirements (from user)
- **Download on demand** — fetch additional models after initial setup
- **Switch between models at runtime** — change active model without app restart if possible
- **Delete unneeded models** — free disk space

### Current architecture analysis
- **`WhisperServerManager`** (`src/CloudJump.Voice/WhisperServerManager.cs`):
  - Manages the `whisper-server.exe` **process lifecycle** (start/stop/restart)
  - Holds `WhisperServerInfo` (binary path) and **model path** as constructor args
  - `StartAsync(modelPath, port)` → launches server with `-m <modelPath>`
  - `StopAsync()` → kills process
  - **No hot-swap API** — the server executable takes the model as a command-line argument at startup. To change models, the process must be **restarted**.
- **`SttService`** (`src/CloudJump.Voice/SttService.cs`):
  - HTTP client talking to `http://localhost:<port>/inference` (or `/v1/audio/transcriptions`)
  - Holds a reference to `WhisperServerManager` via `VoiceComposition`
  - Calls `EnsureServerRunningAsync()` which starts the server with the configured model
- **`VoiceComposition`** (`src/CloudJump.App/VoiceComposition.cs`):
  - Composes `VoiceConfig` → `WhisperServerManager` → `SttService` → `PushToTalkController` → `VoiceSession`
  - Created once at app startup (in `MainWindow.xaml.cs`)
  - Model path comes from `VoiceConfig.WhisperModelPath`

### Design: Model Manager in Settings
**Location:** New Settings page → "Voice" / "Speech Recognition" section

**UI elements:**
| Element | Behavior |
|---------|----------|
| **Current model** (read-only) | Shows active model name + size |
| **Download button** (per model) | Triggers `ModelDownloader.DownloadAsync()` with progress toast; enables "Switch" when done |
| **Switch button** (per downloaded model) | 1. Validates model file exists<br>2. Calls `WhisperServerManager.StopAsync()`<br>3. Updates `VoiceConfig.WhisperModelPath`<br>4. Calls `WhisperServerManager.StartAsync(newModelPath)`<br>5. Updates UI to reflect new active model |
| **Delete button** (per downloaded model, not active) | 1. Confirms with user<br>2. Deletes `ggml-<model>.bin` from models directory<br>3. Disables "Switch" for that model |
| **Auto-download missing** (toggle) | If enabled, missing models are downloaded on-demand when user tries to switch |

**Settings persistence:** Extend `VoiceConfig` (or a new `WhisperModelConfig`) with:
```csharp
public sealed class WhisperModelConfig
{
    public string ModelsDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "models");
    public string ActiveModelId { get; set; } = "small"; // matches WhisperModelCatalog keys
    public List<string> DownloadedModelIds { get; set; } = new();
}
```

### Hot-swap vs restart — documented behavior
| Scenario | Current behavior | Proposed behavior |
|----------|------------------|-------------------|
| Switch model | N/A (not implemented) | **Restart required** — `WhisperServerManager.StopAsync()` → `StartAsync(newModel)`; ~500–1500 ms downtime |
| In-flight transcription during switch | N/A | **Cancel/queue** — `PushToTalkController` should detect server restart and either fail the current utterance with a friendly error ("Model switching, please retry") or queue it |
| App restart | Model persists via config | Same — `VoiceConfig.WhisperModelPath` loads active model on startup |

> **Why restart, not hot-swap?** The `whisper-server.exe` binary loads the model at startup (`-m` flag). The whisper.cpp server does not expose a runtime model-reload endpoint. Adding one would require a fork or upstream contribution. Restart is fast enough (<2 s on modern hardware) and simpler.

---

## 4. Probe existing installs: use user's whisper server if present

### Current behavior
- `WhisperServerManager` assumes it **owns** the server binary and launches it on a dynamic port.
- `SttService` constructs the endpoint as `http://localhost:<port>/inference` (or `/v1/audio/transcriptions`).
- Port is chosen by `WhisperServerManager` (finds free port, passes `--port` to server).

### Proposed probe flow (at app startup / first voice use)
1. **Check settings** for `UseExternalWhisperServer` (bool) + `ExternalWhisperEndpoint` (string, e.g., `http://127.0.0.1:9000`).
2. **If enabled and endpoint set:**
   - HTTP `GET /health` (or `/v1/models`) to probe.
   - If 200 OK → use external server; **skip bundled server launch**.
   - If fails → fall back to bundled server with user notification ("External server unreachable, using built-in").
3. **If not configured:**
   - Auto-probe common ports (9000, 9001, 8080, 8081) on localhost with short timeout (500 ms each).
   - If a responding whisper server is found → prompt user: "Found a whisper server at http://localhost:9000. Use it?" (Yes/No/Always ask).
   - Store preference in settings.
4. **Bundled server** remains the default (zero-config experience).

### Reusing existing endpoint logic
- `SttService` already uses `HttpClient` with configurable `BaseAddress`.
- `VoiceComposition` injects the endpoint via `VoiceConfig.WhisperServerUrl` (or similar).
- **Minimal change:** Make `WhisperServerManager.StartAsync` optional — if `VoiceConfig.UseExternalServer == true`, `EnsureServerRunningAsync()` becomes a no-op (just validates the external endpoint), and `SttService` uses the external URL.

---

## 5. Uninstall: remove provisioned artifacts; keep models (ask user)

### Artifacts to remove on uninstall
| Artifact | Location | Removal method |
|----------|----------|----------------|
| `whisper-server.exe` | `%LOCALAPPDATA%\Programs\CloudJump\` | WiX Component (auto-removed by MSI) |
| `whisper.dll`, `ggml*.dll` | Same | WiX Component (auto-removed) |
| License file | Same | WiX Component (auto-removed) |
| **Downloaded models** | `%LOCALAPPDATA%\CloudJump\models\` | **NOT removed by default** |
| User settings | `%LOCALAPPDATA%\CloudJump\settings.json` | **NOT removed** (user data survives upgrade/uninstall per DESIGN.md §6.11) |
| Logs, cache | `%LOCALAPPDATA%\CloudJump\` | **NOT removed** |

### Recommendation: Ask user about models
- Models can be **large (3 GB for large-v3)** and **re-downloadable**.
- **Proposed uninstall behavior:**
  1. MSI removes program files (binaries, licenses) — standard.
  2. **Custom action** (or first-launch detection on re-install) checks for `%LOCALAPPDATA%\CloudJump\models\`.
  3. If models exist → show a **non-blocking toast/notification**: "CloudJump was uninstalled. Your downloaded Whisper models (~X GB) were kept in `%LOCALAPPDATA%\CloudJump\models\`. You can delete them manually from Settings > Storage, or they'll be reused if you reinstall."
  4. **Do NOT** add a "Delete models" checkbox to the MSI uninstall UI — per-user MSI uninstall UI is minimal (WiX `WixUI_FeatureTree` doesn't support custom dialogs easily), and user data should survive by default (DESIGN.md principle).

> **Rationale:** Disk is the user's call. Models are reusable across installs/upgrades. Deleting them by default would be hostile (re-download = time + bandwidth). The toast informs without blocking.

---

## 6. Integration map: exact touchpoints (describe only — NO edits)

### A. `src/CloudJump.Voice/VoiceComposition.cs` (actually in `CloudJump.App` per grep)
**Role:** Composition root for the entire voice pipeline.  
**Current wiring (simplified):**
```csharp
var voiceConfig = config.Voice;                    // VoiceConfig from settings
var serverManager = new WhisperServerManager(
    whisperServerExePath,                          // bundled or external
    voiceConfig.WhisperModelPath                   // resolved model file
);
var sttService = new SttService(
    serverManager,                                 // ensures server running
    httpClient,
    voiceConfig.WhisperServerUrl                   // localhost:port or external
);
var pushToTalk = new PushToTalkController(
    sttService,
    voiceConfig,
    overlay,                                       // UI for confirmation popups
    inputSimulator
);
var voiceSession = new VoiceSession(pushToTalk, ...);
```
**Integration points for this proposal:**
- `WhisperModelPath` → sourced from `VoiceConfig` (needs to resolve model ID → full path)
- `WhisperServerExePath` → could be null/empty if `UseExternalServer == true`
- `WhisperServerUrl` → overrides localhost:port when using external server

### B. `src/CloudJump.App/MainWindow.xaml.cs`
**Role:** App shell, startup, DI container setup.  
**Current wiring:**
- Creates `VoiceComposition` in `InitializeVoiceAsync()` (called from `OnLoaded`)
- Passes `OverlayService` (for confirmation popups), `InputSimulator`, `DispatcherQueue`
- Holds `VoiceComposition` instance for lifetime of window
- **Settings load/save** happens here (or in `App.xaml.cs`)

**Integration points for this proposal:**
- First-launch model selection dialog → show from `MainWindow.OnLoaded` if `VoiceConfig.SelectedModelId` is unset
- Model manager Settings page → new page in the existing settings UI (navigation from hamburger menu)
- External server probe → run in `InitializeVoiceAsync()` before creating `VoiceComposition`

### C. `src/CloudJump.Voice/WhisperServerManager.cs`
**Role:** Process manager for `whisper-server.exe`.  
**Current API:**
- `StartAsync(modelPath, port, cancellationToken)` → launches process, waits for `/health` ready
- `StopAsync()` → kills process
- `IsRunning` property
- **No model-switch API** — requires restart (see §3)

**Integration points for this proposal:**
- Add `RestartWithModelAsync(newModelPath)` helper: `StopAsync()` → `StartAsync(newModelPath, samePort)`
- Expose `CurrentModelPath` read-only property
- Handle port reuse (same port on restart to avoid `SttService` reconfiguration)

### D. `src/CloudJump.Voice/SttService.cs`
**Role:** HTTP client wrapper for whisper inference endpoint.  
**Current API:**
- `TranscribeAsync(audioStream, cancellationToken)` → POST to `/inference` or `/v1/audio/transcriptions`
- `EnsureServerRunningAsync()` → delegates to `WhisperServerManager`

**Integration points for this proposal:**
- `BaseAddress` becomes configurable (external server URL or `http://localhost:<port>`)
- Graceful handling of 503/connection refused during model switch (retry with backoff or surface friendly error)

### E. `src/CloudJump.Voice/ModelDownloader.cs` / `WhisperServerDownloader.cs`
**Role:** Verified download + extraction with progress.  
**Current API:**
- `DownloadAsync(ModelInfo, destDir, progress, ct)` → returns model file path
- `DownloadAsync(WhisperServerInfo, destDir, progress, ct)` → returns server exe path
- Both: SHA-256 verification (fail-closed), progress reporting, cancellation

**Integration points for this proposal:**
- Reused **as-is** for:
  - Setup-time model download (first launch)
  - On-demand model download (Settings page)
  - Build-time server binary staging (MSI packaging script)

### F. `src/CloudJump.Voice/WhisperModelCatalog.cs` / `WhisperServerCatalog.cs`
**Role:** Pinned metadata (URLs, SHA-256, sizes, filenames).  
**Current state:** Static readonly fields with pinned values.  
**Integration points:** Single source of truth for all download/verify logic. No changes needed.

### G. Packaging WiX fragments (`packaging/Product.wxs`, `packaging/build-installer.ps1`)
**Role:** Per-user MSI build pipeline.  
**Current flow:** publish → harvest → build MSI.  
**Integration points for this proposal:**
- **`build-installer.ps1`** (step 3.5): Download/verify/extract whisper server ZIP into publish dir before harvest.
- **`Product.wxs`**: No changes needed — harvested files become Components automatically.
- **License**: Add whisper.cpp MIT license to publish (e.g., `licenses/whisper-cpp-MIT.txt`) so it installs with the app.

### H. `src/CloudJump.Voice/VoiceConfig.cs` (and settings persistence)
**Role:** Configuration DTO for voice pipeline.  
**Current fields:** `WhisperModelPath`, `WhisperServerUrl`, `Language`, `VadThreshold`, etc.  
**Integration points for this proposal:**
- Add: `SelectedModelId` (string, e.g., "small"), `ModelsDirectory` (string), `UseExternalServer` (bool), `ExternalServerUrl` (string?), `DownloadedModelIds` (List<string>)
- Persist to `%LOCALAPPDATA%\CloudJump\settings.json` (existing mechanism)

---

## Summary of deliverables (for completion note)

### Part 1 — De-jargon copy changes (FB-5)
| File | Line | Before | After |
|------|------|--------|-------|
| `src/CloudJump.App/MainWindow.xaml.cs` | 235 | `"Overlay demo — no confirmation is pending (pill presenter owns confirmations)."` | `"Overlay demo — no confirmation is pending (confirmation popup handles confirmations)."` |
| `src/CloudJump.App/MainWindow.xaml.cs` | 249 | `"Overlay demo: state pill + #12 highlight over the foreground window (auto-hides in 8 s)."` | `"Overlay demo: confirmation popup + #12 highlight over the foreground window (auto-hides in 8 s)."` |

**Grep proof no user-visible "pill" remains in App resources:**
```bash
$ grep -ri "pill" src/CloudJump.App/ --include="*.xaml" --include="*.cs" | grep -v "// " | grep -v "ConfirmationPill" | grep -v "pill presenter"
# Returns only the XAML comment on MainWindow.xaml:69 (developer-facing, not user-visible)
```
> Note: `ConfirmationPillViewModel`, `ConfirmationPillPresenter`, `ConfirmationPill` class names are **internal code identifiers** — not user-visible strings. The task explicitly targets "user-visible strings containing 'pill' (hover/help text for test confirmation, auto-proceed on timeout, confirmation UI, etc.)". Code identifiers are out of scope.

### Part 2 — Proposal document
**Path:** `docs/PROPOSAL-whisper-setup.md`  
**Sections:**
1. Bundle `whisper-server.exe` in the MSI (licensing, binary source, SHA-256 pinning, MSI integration, license shipping)
2. End-of-setup model choice (catalog, UX flow, download-with-progress options)
3. Model manager (Settings UI, download/switch/delete, hot-swap vs restart analysis)
4. Probe existing installs (probe flow, reuse endpoint logic)
5. Uninstall (artifacts removed, models kept with ask-user recommendation)
6. Integration map (VoiceComposition, MainWindow, WhisperServerManager, SttService, ModelDownloader, Catalogs, WiX, VoiceConfig)

---

**No code behavior changes beyond strings.** This is a design document only — implementation tasks (if approved) would be separate kanban cards.