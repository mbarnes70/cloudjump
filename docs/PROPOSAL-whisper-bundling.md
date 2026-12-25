# PROPOSAL — FB-16b: Bundling whisper-server.exe into the MSI

**Status:** PROPOSAL (docs-only). No code, packaging, or test changes in this document. Implementation is gated on orchestrator/user approval.
**Origin:** `docs/FEEDBACK-V1.1-TRIAL-2026-12-24.md` FB-16b ("bundle whisper in MSI + setup-time voice/model choice"). FB-16a (fresh-install download crash) is already fixed and committed (db686a8), so bundling is an **enhancement** (offline + zero-click first run), not a blocker fix.
**Date:** 2026-12-25. Author: freellmapi-3.

---

## 1. Current state (read-only, verified against the live tree)

### 1.1 Path resolution — `src/CloudJump.Core/Settings/WhisperServerPathResolver.cs`

The resolver is the single source of truth for "where is the exe":

| Member | Line | Contract |
|---|---|---|
| `Resolve(configuredPath, localAppDataRoot)` | :27 | A non-blank configured path wins (trimmed, even if missing). Blank/null/whitespace → canonical path **only if that file exists**, else `""` (never fabricates a path for status — P2-40). |
| `ResolveDownloadDirectory(configuredPath, localAppDataRoot)` | :50 | Download destination: the configured exe's directory if set, else the canonical directory. Never returns null/empty (this is the FB-16a fix). |
| `CanonicalServerPath(localAppDataRoot)` | :70 | `%LOCALAPPDATA%\CloudJump\whisper\whisper-server.exe` (root injectable for tests). |

### 1.2 Who consumes it — `src/CloudJump.App/MainWindow.xaml.cs`

- Settings-load prefill: `WhisperServerExeBox.Text = WhisperServerPathResolver.Resolve(settings.Voice.ServerExecutablePath)` — **:372**.
- Voice enable: resolve → persist into `settings.Voice.ServerExecutablePath` → `VoiceComposition.TryCreate(settings)` — **:566–571**.
- Missing-server status hint names `CanonicalServerPath()` — **:580**.
- "Download Voice Server" destination: `ResolveDownloadDirectory(WhisperServerExeBox.Text.Trim())` — **:644**; short-circuits when `WhisperServerDownloader.IsServerPresentAndValid(destDir)` — **:651**.

### 1.3 Composition gate — `src/CloudJump.App/VoiceComposition.cs`

`TryCreate(...)` (**:68**) reads `voice.ServerExecutablePath` as-is (**:88**, `Trim() ?? ""`) and requires `File.Exists(serverExe)` (**:95**) before composing. It does **not** call the resolver itself — MainWindow resolves and persists first, so the resolver is the only place a new search location would be added.

### 1.4 Where the FB-16a download lands

The downloader extracts the pinned ZIP into the directory from `ResolveDownloadDirectory` — on a fresh install, the canonical dir `%LOCALAPPDATA%\CloudJump\whisper\` (MainWindow.xaml.cs:644–645 creates it first).

### 1.5 The pinned asset — `src/CloudJump.Voice/WhisperServerCatalog.cs`

- `ServerSha256 = "ecca07b2…db582b"` — **:59**; `ServerDownloadUrl = https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip` — **:67**; `ServerSizeBytes = 9_168_428` — **:72**; `ExpectedExeName = "whisper-server.exe"` — **:87**. ZIP layout: everything under a `Release/` prefix; the downloader strips it.

### 1.6 Verified ZIP contents (new verification, 2026-12-25)

I downloaded the pinned ZIP and re-verified: **9,168,428 bytes, SHA-256 matches the catalog pin exactly.** It contains **41 files** (not 16 — the FB-16b task note undercounts; 15 DLLs + 26 exes, all under `Release/`). Static import analysis (string/import-table scan of the binaries) shows what `whisper-server.exe` actually needs:

**Minimal runtime set (6 files, ≈ 4.4 MB extracted):**

| File | Role |
|---|---|
| `whisper-server.exe` | 747,520 B — the server itself |
| `whisper.dll` | 1,315,840 B — whisper.cpp core |
| `ggml.dll` | 62,464 B — thin layer over ggml-base |
| `ggml-base.dll` | 730,112 B — ggml core, loads a CPU backend at runtime |
| `ggml-cpu-x64.dll` | 859,136 B — generic CPU backend (required fallback) |
| `ggml-cpu-sse42.dll` | 854,016 B — baseline CPU backend |

Plus the 7 optimized `ggml-cpu-*` variants (alderlake/cannonlake/cascadelake/haswell/icelake/sandybridge/skylakex, ≈ 7.3 MB) for best CPU dispatch. `SDL2.dll`, `llama.dll`, `parakeet.dll` and the 25 other exes are **not needed** by `whisper-server.exe` (no references in server.exe/whisper.dll/ggml binaries).

**Risk note (applies equally to the download path today):** these are MSVC builds — `whisper-server.exe` statically imports `MSVCP140.dll`, `VCRUNTIME140.dll`, `VCRUNTIME140_1.dll` (VC++ 2015–2022 x64 runtime, usually present on Win10/11 but not guaranteed on clean machines). The ZIP does not bundle them. Worth verifying on a clean VM during implementation.

### 1.7 Installer today — `packaging/`

Zero `whisper` references in `Product.wxs` / `Product.arm64.wxs`. **Important correction to the FB-16b task premise:** the MSI is **per-user**, not per-machine — `Product.wxs` installs to `%LOCALAPPDATA%\Programs\CloudJump` with `Scope="perUser"`. There is no Program Files write and no elevation concern for any option below; "install dir" means `%LOCALAPPDATA%\Programs\CloudJump`. `Components.wxs` is harvest-generated (`build-installer.ps1` harvests the publish output; files get stable GUIDs from their relative paths). `build-arm64-installer.ps1` exists, but the pinned whisper asset is **x64-only** — an ARM64 bundle needs an arm64 whisper.cpp build (open question, out of scope here).

---

## 2. Install-location OPTIONS

### Option A — Bundle the loose files into the MSI install dir (`%LOCALAPPDATA%\Programs\CloudJump\whisper\`)

- **Build time:** extend `build-installer.ps1` with a stage step: download the pinned ZIP, verify SHA-256 + size against the catalog constants, extract the minimal set (or all of it) into the publish output under `whisper\`; harvest picks it up automatically (new files → new stable GUIDs).
- **WiX impact:** none beyond harvest (or an explicit `<Directory Id="WhisperDir">` + component if we want deterministic naming).
- **Resolver/app impact:** `Resolve()` needs an **additive** third fallback: after the canonical check, check the bundled path. Core must stay pure → add an optional `bundledPath` parameter that the App layer computes (`Path.Combine(AppContext.BaseDirectory, "whisper", "whisper-server.exe")`) and injects at MainWindow.xaml.cs:372/566. Contract preserved: configured path still wins; blank → `""` when nothing exists anywhere (P2-40 intact). `ResolveDownloadDirectory` unchanged (downloads always land in the canonical dir). If both a bundled copy and a downloaded copy exist, document a deterministic order (recommend: configured → canonical → bundled, so a user-updated download beats the shipped version).
- **Offline:** ✅ fully offline first run for the **binary**. The **model** (small ~488 MB / turbo ~1.6 GB, DESIGN.md §6.5:219) is still a first-run network download — see §4.
- **Cons:** resolver change + test surface (Core.Tests has 9 resolver cases to extend); uninstall leaves a stale configured path pointing into the removed install dir (TryCreate fails with the exact-path error — acceptable, download path recovers); MSI grows ~4.4–13.5 MB (negligible vs the self-contained publish).

### Option B — Ship the pinned ZIP in the MSI; extract to the canonical dir at first run

- **Build time:** same stage step as A, but ship the **ZIP itself** (9.17 MB) into the install dir (e.g. `AppContext.BaseDirectory\whisper-bin-x64.zip`), hash-pinned at build time from the same catalog constants.
- **WiX impact:** none beyond harvest (one extra file).
- **Resolver/app impact: ** **zero resolver change.** The extractor writes into `%LOCALAPPDATA%\CloudJump\whisper\` — the exact location the current resolver already checks and the downloader already targets. Smallest possible app change: a first-run provision step (called from the voice-enable / onboarding path) that, when the canonical exe is absent, verifies the bundled ZIP's SHA-256 against `WhisperServerCatalog.ServerSha256`, then extracts with the same `Release/`-prefix stripping the downloader uses. Fail-closed: bad hash → no extraction, fall through to the existing "expected at <canonical>" status hint (MainWindow.xaml.cs:580). Bonus: `IsServerPresentAndValid` (MainWindow.xaml.cs:651) then reports "server: installed" for the download button on bundled installs — the download button becomes a no-op/repair path.
- **Offline:** ✅ binary works offline; model still needs network (§4).
- **Cons:** extraction happens at runtime, not at MSI time (a WiX custom action could do it at install, but per-user deferred CAs for file ops are an anti-pattern; first-run extraction is app code — testable, logged to boot.log, no CA risk); ~9.2 MB wasted disk for the ZIP after extraction (delete after successful extract, or keep as the offline repair source — recommend keep + hash check).

### Option C — Status quo: keep download-on-first-run (FB-16a fix)

- **Build time / WiX / resolver:** no changes at all.
- **Offline:** ❌ requires network on first run; a fresh offline install has no voice.
- **The user's ask** ("voice should be part of setup"): only partially met — nothing downloads during setup itself, but the user still must click "Download Voice Server" and "Enable Voice", and the model download always needs network regardless of A/B/C (unless we also bundle a model — see §4). C defers the binary to a click instead of setup; it does not change the model story.

### Comparison

| | A: loose files in install dir | B: ZIP + first-run extract | C: download only |
|---|---|---|---|
| Offline binary on first run | ✅ | ✅ | ❌ |
| Resolver change | additive 3rd fallback + tests | **none** | none |
| New WiX surface | harvest only | harvest only | none |
| Reuses download/verify machinery | partially | **fully** (same hash pin, same extract logic, same dest) | n/a |
| Download button on bundled install | still downloads (harmless) | "already installed" no-op | n/a |
| Upgrade story | harvested GUIDs handle replace | re-extract on hash mismatch | n/a |
| Failure mode on hash mismatch | shipped-broken MSI (build-time gate) | runtime fail-closed + status hint | runtime fail-closed |
| Disk cost | 4.4–13.5 MB | 9.2 MB ZIP (+ extracted) | 0 until download |
| Risk of resolver/P2-40 regression | low but nonzero | **zero** | zero |

---

## 3. Resolve() semantics — explicit non-negotiables

Whichever option is chosen, `Resolve()`'s contract must **not** change:

1. A non-blank configured path wins, trimmed, even when the file is missing.
2. A blank configured value → `""` for status when no candidate exists — **never fabricate a path for status** (P2-40).
3. The canonical `%LOCALAPPDATA%` location remains the download destination (`ResolveDownloadDirectory`); the FB-16a never-null guarantee stays.
4. Any new search location (Option A) is **additive only**, appended after the canonical check, with the check order documented in the XML doc comment and pinned by new Core.Tests cases.

Option B requires none of this — its zero-resolver-change property is the main reason it is recommended.

---

## 4. Setup-time voice/model choice UI (absorbing FB-10) — OUT OF SCOPE for now

The "voice on/off + initial model (large/small) with progress" screen would need: a new onboarding step with a toggle + model picker + progress UI, a background model download (Hugging Face, pinned revision + SHA-256 per DESIGN.md §6.5), and wiring into the existing `Voice` settings (`Model`, `ServerExecutablePath`). **This SERIALIZES with the FB-18 onboarding work (MainWindow/onboarding layout regions are owner-walled)** — it must be scheduled after the FB-18 fix batch lands, not implemented alongside bundling.

Two framing points for the orchestrator:

- **Bundling the binary ≠ voice out of the box.** The STT model (small ~488 MB / turbo ~1.6 GB) cannot reasonably ship in the MSI (size, per-user choice, DESIGN.md explicitly makes model download a user decision). Even with A or B, a fresh install needs one network step for the model. "Fully offline voice" would require shipping a model — a separate, much larger decision (license display per DESIGN.md §10:369, +488 MB–1.1 GB MSI).
- **ARM64 gap:** the pinned asset is x64-only. arm64 installs need either an arm64 whisper.cpp asset (new pin, new catalog entry) or no bundling on arm64. Must be decided before implementation.

---

## 5. Recommendation

**Option B (ship the pinned ZIP; extract to the canonical dir at first run), with Option A as the documented fallback if the orchestrator prefers install-dir binaries.**

Rationale: zero resolver/P2-40 risk, full reuse of the existing hash-pin + extract + status machinery, identical on-disk outcome to the (already-fixed) download path, trivially testable, and it directly answers the trial feedback — a fresh install gets a working whisper server with no download click and no network for the binary.

**Smallest safe implementation slice (for approval; ~2 code files + 1 build script + tests):**

1. `packaging/build-installer.ps1` (+ arm64 variant **skipped pending the ARM64 decision**): stage step — download pinned ZIP, verify SHA-256/size from `WhisperServerCatalog` constants, copy into the publish output (harvested into the MSI).
2. `src/CloudJump.Voice/` (or App): `BundledServerProvisioner` — given the canonical dir and the bundled ZIP path: if exe absent → verify ZIP SHA-256 → extract (same `Release/` strip as the downloader) → re-verify `IsServerPresentAndValid`; log every step; fail closed.
3. Call it from the voice-enable path before `TryCreate` (MainWindow.xaml.cs:563-ish) or the first-run onboarding hook.
4. Unit tests: hash-mismatch → no extraction; zip present + valid → files land in canonical dir; existing install → no-op. Reuse the Core.Tests TempDir convention.
5. **Not in this slice:** model bundling, setup-time model UI (FB-18 serialization), ARM64, resolver changes.

---

## 6. Open questions for the orchestrator/user

1. Approve Option B (or pick A/C)?
2. ARM64: block bundling on arm64 installs for now, or source an arm64 whisper.cpp build?
3. Keep the 9.2 MB ZIP in the install dir after first-run extraction (offline repair source) or delete it?
4. Should the minimal 6-file set be bundled, or all 15 DLLs (best CPU dispatch at +7.3 MB)? Recommend all 15 — one pinned asset, no per-CPU staging logic.
5. Schedule: FB-16b implementation after the FB-18 batch (onboarding serialization), per the release plan.
