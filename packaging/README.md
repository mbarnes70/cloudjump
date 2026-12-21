# packaging/

Per-user Windows installer for CloudJump (DESIGN.md §6.11, task P2-13).

## What's here

| File                  | Purpose                                                                  |
| --------------------- | ------------------------------------------------------------------------ |
| `Product.wxs`         | WiX v5 MSI authoring: per-user package, features, shortcuts, uninstall entry. |
| `Product.arm64.wxs`   | ARM64 WiX v5 package: twin of `Product.wxs` (distinct UpgradeCode, pinned ProductCode — see ARM64 section). |
| `build-installer.ps1` | Pipeline: publish → harvest → build MSI → SHA-256 checksums file.         |
| `build-arm64-installer.ps1` | ARM64 pipeline (Phase 5): win-arm64 publish → harvest → build MSI → SHA-256 → identity verify. |
| `dotnet-tools.json`   | Local dotnet tool manifest pinning the WiX v5 CLI (5.0.2).                |
| `license.rtf`         | License text shown by the installer wizard.                               |
| `out/`                | Build output (gitignored): `publish/`, `Components.wxs`, MSI, `.sha256`.  |

## Prerequisites

- Windows 10 2004+ / 11, x64.
- .NET SDK (10.0.x used here) — user-level install, no admin needed.
- Network for the first `dotnet tool restore` (WiX v5.0.2 from nuget.org;
  cached in the user NuGet cache afterwards).
- **No admin rights at any point**: WiX runs as a user-level dotnet local
  tool, and the MSI installs per-user (`Scope="perUser"`, files under
  `%LOCALAPPDATA%\Programs\CloudJump`).

## Build

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File packaging\build-installer.ps1
```

Options: `-Configuration Debug|Release` (default Release), `-SkipPublish`
(reuse the existing `out/publish` output).

## Outputs

- `out/CloudJump-<ver>-x64.msi` — the installer (per-user, unsigned).
- `out/CloudJump-<ver>-x64.msi.sha256` — sha256sum-compatible checksums
  file (`<hash>  <filename>`).
- Product version comes from `<Version>` in `src/CloudJump.App/CloudJump.App.csproj`
  (single source of truth); `build-installer.ps1` reads it and passes it to
  WiX as `-d ProductVersion=...`.
- `out/Components.wxs` is generated (harvested publish output, one component
  per file, stable GUIDs derived from relative paths) — never edit it.

## Building the ARM64 MSI

The x64 pipeline above is unchanged. The ARM64 pipeline is a sibling script:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File packaging\build-arm64-installer.ps1
```

Same options as the x64 script: `-Configuration Debug|Release` (default
Release), `-SkipPublish` (reuse existing `out/publish-arm64`).

Outputs: `out/CloudJump-<ver>-arm64.msi` + `.sha256` (same
sha256sum-compatible format); intermediates `out/publish-arm64/` and
generated `out/Components.arm64.wxs` (never edit).

### Why `-p:PlatformTarget=AnyCPU` is required

`CloudJump.App.csproj` pins `<PlatformTarget>x64</PlatformTarget>` and
`<RuntimeIdentifier>win-x64</RuntimeIdentifier>`. A bare
`dotnet publish -r win-arm64` conflicts with the x64 platform pin and fails
with NETSDK1032. The ARM64 script overrides both on the command line:
`-p:PlatformTarget=AnyCPU` + `-p:RuntimeIdentifier=win-arm64` (plus
`-p:SelfContained=true` to suppress the NETSDK1190 warning about the
incompatible pair). The x64 path is not affected.

### Package identity (`Product.arm64.wxs`)

`Product.arm64.wxs` is a twin of `Product.wxs` with two deliberate
differences, both documented in the .wxs header:

- **Distinct UpgradeCode** `{BEE150EC-A380-B8CC-DF74-D20AEAC14B7D}` — the
  x64 line keeps `{70C47237-74FA-4B96-B276-0A6B01DA1DBC}`. A distinct
  UpgradeCode means `MajorUpgrade` can never cross architectures: an
  x64 upgrade will not detect the arm64 package, and vice-versa.

- **Pinned ProductCode** `{7A385FDE-853F-1C64-F321-34A38CE4191F}` — set
  via the `ProductCode` attribute on `<Package>`; WiX v5.0.2 honours this
  at build time (verified 2026-12-21: the value appears verbatim in the
  MSI Property table after decompile). The x64 package does not pin a
  ProductCode, so each x64 MSI gets a randomly auto-generated one; the
  pinned arm64 value therefore cannot collide with any x64 build. Note:
  passing `-d ProductCode=...` on the CLI is ignored by WiX v5 5.0.2
  (verified), so the pin must live in the .wxs.

  Both GUIDs are derived deterministically as the uppercase GUID form of
  the first 16 bytes of `SHA256("cloudjump-arm64-upgradecode")` and
  `SHA256("cloudjump-arm64-productcode")` respectively. Step 7 of
  `build-arm64-installer.ps1` decompiles every built MSI and fails the
  build if either GUID is missing.

### What was verified (2026-12-21, x64 build machine)

- ARM64 pipeline end-to-end: win-arm64 publish → harvest → WiX build →
  SHA-256 → decompile-verify, all steps succeeded (exit 0).
- The published `CloudJump.App.exe` in `out/publish-arm64/` carries PE
  machine type `0xAA64` (ARM64) — the native arm64 .NET runtime header
  is correct.
- The built MSI carries the pinned ProductCode `{7A385FDE-...}` and the
  distinct UpgradeCode `{BEE150EC-...}` (verified by decompiling the MSI
  to `.wxi` and grepping both values).
- The `.sha256` file matches the MSI on recompute.
- The x64 pipeline was re-run in the same session and still builds the
  x64 MSI successfully (regression check passed).

### Known limitations

- **No ARM64 test hardware available.** Live install/launch verification
  on a real ARM64 Windows machine is deferred to a follow-up task.
- **Windows App SDK runtime requirement.** The app is a self-contained
  WinUI 3 app (`WindowsAppSDKSelfContained=true`); the arm64 bundle ships
  the ARM64 Windows App SDK runtime pack from NuGet (the same way the x64
  bundle ships the x64 pack). If the app is ever launched on a machine
  outside the self-contained install, it requires the ARM64 Windows App
  SDK runtime.
- **No ARM64-specific dependency failures found in the 2026-12-21 build.**
  All NuGet packages restored and published cleanly for `win-arm64`.

## Verify before install (§6.11)

The package is unsigned, so SmartScreen may warn until a signing budget
exists. Verify the SHA-256 first (Freefall install.sh pattern):

```powershell
$h = (Get-Content .\CloudJump-0.1.0-x64.msi.sha256 -Raw).Split(' ')[0].Trim()
if ((Get-FileHash .\CloudJump-0.1.0-x64.msi -Algorithm SHA256).Hash -ine $h) { throw 'SHA-256 mismatch - do not install' }
msiexec /i .\CloudJump-0.1.0-x64.msi
```

## Verified on this machine (2026-12-19, Windows 11 build 26300)

Verification ran against a **stub publish payload** (`-SkipPublish`) because the
app source currently has a compile break unrelated to packaging (see Blockers).
The installer mechanics themselves are fully exercised:

- MSI builds with 0 errors / 0 warnings; SHA-256 checksum file matches on recompute.
- Installs per-user without admin; Start-menu shortcut created; optional desktop
  shortcut via `ADDLOCAL=DesktopShortcutFeature`.
- Uninstall entry present under `HKCU\...\Uninstall` (Settings > Apps / Control
  Panel); uninstall removes program files + shortcuts with **zero residue** and
  preserves user data (`%LOCALAPPDATA%\CloudJump` is never touched).
- Note: on this build the MSI engine does **not** write the per-user display-info
  key on its own (reproduced with a minimal WiX v5 package), so
  `UninstallEntryComponent` authors the ARP entry explicitly.

### Uninstall-residue fix (2026-12-19)

Early authoring reused fixed component GUIDs across many rebuild/test cycles.
Orphaned product registrations left by those cycles made the engine refuse to
remove the Start-menu shortcut ("Disallowing uninstallation ... another client
exists"). Fix: the three hand-authored component GUIDs (`StartMenuShortcut`,
`DesktopShortcut`, `UninstallEntry`) were regenerated; harvested `cmp_*` GUIDs
stay path-derived. A clean-slate install -> uninstall cycle now leaves no `.lnk`,
no install dir, and no registry values. `ProductCode` is auto-generated per build
by WiX v5 (the `Package` element has no `Id` attribute); `MajorUpgrade` removes
prior same-`UpgradeCode` products on upgrade. **When iterating on the MSI by hand,
uninstall the previous build before installing the next.**

## Blockers (outside packaging ownership)

- None. The `MainWindow.xaml.cs` / `GuideNarration` compile break was
  resolved on 2026-12-21; the source now compiles cleanly without stub
  payloads. The x64 and arm64 packaging pipelines are both verified and
  producing correct MSIs.

- (If you are reading this before the source break is fixed:) `dotnet
  publish src/CloudJump.App` fails with `NETSDK1032: The RuntimeIdentifier
  platform 'win-arm64' and the PlatformTarget 'x64' must be compatible`. See
  the ARM64 section for the `-p:PlatformTarget=AnyCPU` override.

## Follow-ups

- ✅ ARM64 build leg (P5-ARM64) — delivered 2026-12-21: new
  `packaging/build-arm64-installer.ps1` + `Product.arm64.wxs`, script runs
  end-to-end, MSI produced with pinned ProductCode `{7A385FDE-853F-1C64-F321-34A38CE4191F}`
  and distinct UpgradeCode `{BEE150EC-A380-B8CC-DF74-D20AEAC14B7D}`,
  x64 regression passes. Review requested.

- Code signing (OV/EV) when budget allows; until then, checksum verification.

- Updater (Ed25519-signed release manifest, consent-based self-update) —
  separate task.

- Real publish + MSI install/uninstall on real ARM64 test hardware —
  deferred pending hardware acquisition.