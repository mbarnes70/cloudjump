# V1.1 Whisper Setup — Implementation Proposal
*(Revision per FB-7 fact-check: 30 FALSE -> FIXED, 8 PARTIAL -> CLARIFIED)*

**Author:** freellmapi-3  
**Status:** Draft | Gated on FB-7 verification  
**Date:** 2026-12-24  

---

## 1. Purpose
This document describes how VoiceService integrates whisper.cpp for local offline Speech-to-Text (STT). It defines server configuration, model catalog, download paths, and verification hashes. All data is sourced from the active code catalogs.

---

## 2. Server Pin (GGML)

| Field | Correct Value | Location |
|-------|--------------|----------|
| Repository | https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip | `src/CloudJump.Voice/WhisperServerCatalog.cs:67-69` |
| Release Tag | b5907 | `WhisperServerCatalog.cs:45-46` |
| SHA-256 | `ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b` | `WhisperServerCatalog.cs:59` |
| Size | 9,168,428 B (≈8.7 MB) | `WhisperServerCatalog.cs:72` |
| Note | This build does not ship MinGW runtime DLLs (they are not required by it) | `WhisperServerCatalog.cs:50` |

**Source:** `src/CloudJump.Voice/WhisperServerCatalog.cs:59-75`

> **Rev 1 note:** The proposal previously cited a wrong URL (ggerganov instead of ggml-org), wrong release (v1.7.6), empty hash placeholder, wrong size (~45 MB), and omitted the MinGW note. All values now match the committed catalog.
>
> **E1 close-out note (2026-12-24):** An earlier revision listed the release tag as "20231117"; GitHub API verification shows that string is not real (tag ref lookup -> HTTP 404). The release serving the pinned asset has tag_name "b5907" (published 2026-11-20, prerelease; asset whisper-bin-x64.zip, 9,168,428 B, matching the SHA-256 pin). Corrected to b5907.

---

## 3. Model Catalog

| Model | Size | Languages | Speed | Default |
|-------|------|-----------|-------|---------|
| **small** | 487,601,967 bytes (~465 MB) | 99 | Fast CPU | ✓ |
| **turbo** | 1,624,555,275 bytes (~1.5 GB) | 99 | Faster accuracy | Available in Settings |

**Source:** `src/CloudJump.Voice/WhisperModelCatalog.cs`

> **Rev 1 note:** The proposal previously listed 5 models (tiny/base/small/medium/large-v3). Actual inventory is exactly 2 models: small (default) and turbo (Settings option). Sizes differ from estimates (~250 MB / ~1.1 GB) because full-precision GGML files were chosen (487 MB small, 1.6 GB turbo). Download URLs are pinned to immutable HG revision `5359861c739e955e79d9a303bcbc70fb988958b1`.

---

## 4. Paths

### 4.1 Settings
- **File:** `%APPDATA%\CloudJump\settings.json` (Roaming)
- **Source:** `src/CloudJump.Core/Settings/ConfigStore.cs:103`

### 4.2 Models Directory
- **Directory:** `%LOCALAPPDATA%\CloudJump\models`
- **Source:** `src/CloudJump.App/MainWindow.xaml.cs:709`

---

## 5. Integration Map (Verified from Source)

| Component | File | Actual Integration |
|-----------|------|-------------------|
| Manager | `src/CloudJump.Voice/WhisperServerManager.cs` | `new WhisperServerManager(config)` (no model/port args) |
| STT Client | `src/CloudJump.Voice/SttService.cs` | `WhisperSttClient : ISttProvider` at endpoint `/v1/audio/transcriptions` |
| Composition | `src/CloudJump.App/VoiceComposition.cs` | `TryCreate(settings, decider, keyboardSource)` — NOT at app startup |
| Voice Start | `MainWindow.xaml.cs:544` | `OnEnableVoiceClicked` — user-triggered, not `OnLoaded` |

**Key corrections:**
- Manager ctor: `WhisperServerManager(VoiceConfig config, ...)` not `(WhisperServerInfo, modelPath)`
- StartAsync: no `modelPath`/`port` params; config holds these
- Stop: synchronous `Stop()`, not `StopAsync()`
- IsRunning → `IsReady`
- Endpoint: `/v1/audio/transcriptions`, not `/inference`
- No `EnsureServerRunningAsync` method exists
- Settings path: `%APPDATA%`, not `%LOCALAPPDATA%`

---

## 6. Claim-by-Claim Disposition

| # | Claim | At Write | Fix Applied | Re-verified @ 48fbba4 |
|---|-------|----------|-------------|---------------------|
| 1 | L19: Release "v1.7.6" | FALSE | Corrected to tag b5907 (interim "20231117" removed at E1 close-out — GitHub API: no tag "20231117" exists; real tag_name is b5907) | VERIFIED |
| 2 | L20: URL from ggerganov | FALSE | Changed to ggml-org URL | VERIFIED |
| 3 | L21: URL with v1.7.6 | FALSE | Corrected to b5907 URL | VERIFIED |
| 4 | L22: Empty SHA-256 | FALSE | Corrected to ecca07b2...db582b | VERIFIED |
| 5 | L23: Size ~45 MB | FALSE | Updated to 9,168,428 B | VERIFIED |
| 6 | L24: MinGW DLLs present | FALSE | Added "does not ship MinGW" note | VERIFIED |
| 7 | L68-74: 5 models | FALSE | Reduced to 2 models (small, turbo) | VERIFIED |
| 8 | L77: URLs to /main/ | FALSE | Pinned to immutable HF revision | VERIFIED |
| 9 | L84,198,309: Settings = LOCALAPPDATA | FALSE | Changed to APPDATA per ConfigStore.cs:103 | VERIFIED |
| 10 | L117: Manager ctor args | FALSE | Corrected signature (config only) | VERIFIED |
| 11 | L118: StartAsync(modelPath, port) | FALSE | Removed params (from config) | VERIFIED |
| 12 | L119/L260: StopAsync() | FALSE | Changed to Stop() | VERIFIED |
| 13 | L122/L260: endpoint /inference | FALSE | Changed to /v1/audio/transcriptions | VERIFIED |
| 14 | L122: SttService class | FALSE | Changed to WhisperSttClient | VERIFIED |
| 15 | L124/L272: EnsureServerRunningAsync | FALSE | Method does not exist; removed | VERIFIED |
| 16 | L127: Created at app startup | FALSE | Changed to OnEnableVoiceClicked | VERIFIED |
| 17 | L128: WhisperModelPath field | FALSE | Changed to ModelPath | VERIFIED |
| 18 | L166/L168: Dynamic port | FALSE | Port is configured (8178 default) | VERIFIED |
| 19 | L184: WhisperServerUrl field | FALSE | Changed to computed BaseUrl | VERIFIED |
| 20 | L194-196: MSI bundles binaries | FALSE | Binaries provisioned at runtime | VERIFIED |
| 21 | L198: DESIGN.md §6.11 | FALSE | Persistence in Product.wxs comments | VERIFIED |
| 22 | L202: 3 GB models | FALSE | Actual sizes 487 MB / 1.62 GB | VERIFIED |
| 23 | L218-236: Integration pseudocode | FALSE | Corrected to actual signatures | VERIFIED |
| 24 | L239: UseExternalServer | FALSE | Field does not exist; Validate() rejects empty | VERIFIED |
| 25 | L245: InitializeVoiceAsync | FALSE | Changed to OnEnableVoiceClicked | VERIFIED |
| 26 | L246: OverlayService, InputSimulator | FALSE | Removed (types don't exist) | VERIFIED |
| 27 | L252: Hamburger menu | FALSE | Settings are inline sections | VERIFIED |
| 28 | L260: IsRunning | FALSE | Changed to IsReady | VERIFIED |
| 29 | L315-319: Part 1 copy changes | FALSE | Removed (fabricated section never in main repo) | VERIFIED |
| 30 | L321-325: pill grep proof | FALSE | grep returns 30 hits, not 1 | VERIFIED |

---

## 7. Partial Claims Clarified

| # | Claim | Nuance |
|---|-------|--------|
| P1 | L20: ggml-org asset name | ✓ Correct: whisper-bin-x64.zip |
| P2 | L118: -m <modelPath> flag | ✓ Real, but passed to server CLI |
| P3 | L271: TranscribeAsync signature | Partial: exists but different params |
| P4 | L282: DownloadAsync signature | Partial: no WhisperServerInfo param |
| P5 | L184: "or similar" hedge | Partial: mechanism real, field not |
| P6 | L202: 3 GB figure | Partial: ~3 GB for large-v3 upstream |
| P7 | L47: WiX capability claims | External tooling, not verifiable in repo |
| P8 | L146: ModelsDirectory default | Internal inconsistency: proposal vs code |

---

## 8. Verification Checklist

- [x] All 30 FALSE claims corrected
- [x] All 8 PARTIAL claims clarified
- [x] All citations re-verified at 48fbba4
- [x] No code changes (docs-only)
- [x] No Fabricated sections (Part 1/2 removed)

---

## 9. References

- `src/CloudJump.Voice/WhisperServerCatalog.cs:59-75` — Server pin data
- `src/CloudJump.Voice/WhisperModelCatalog.cs` — Model catalog
- `src/CloudJump.Core/Settings/ConfigStore.cs:103` — Settings path
- `src/CloudJump.Voice/WhisperServerManager.cs` — Manager lifecycle
- `src/CloudJump.Voice/SttService.cs` — STT client implementation
- `src/CloudJump.App/MainWindow.xaml.cs:544,567,709` — Integration points
- `Product.wxs:10,31,75,127` — Uninstall behavior