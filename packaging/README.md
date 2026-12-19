# packaging/

Per-user Windows installer for CloudJump (DESIGN.md §6.11, task P2-13).

## What's here

| File                  | Purpose                                                                  |
| --------------------- | ------------------------------------------------------------------------ |
| `Product.wxs`         | WiX v5 MSI authoring: per-user package, features, shortcuts, uninstall entry. |
| `build-installer.ps1` | Pipeline: publish → harvest → build MSI → SHA-256 checksums file.         |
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

- `dotnet publish src/CloudJump.App` fails: `MainWindow.xaml.cs` references a
  `GuideNarration` element that `MainWindow.xaml` does not define. Reproduces
  after deleting `obj/` + `bin/`, so it is a committed-tree break, not stale
  artifacts. Until it is fixed, only stub-payload verification is possible; the
  real publish output and the "exe launches" check are pending. App source is
  owned by another task.

## Follow-ups

- Re-run the full pipeline (real publish) once the app compiles; confirm the exe
  launches and the real MSI installs/uninstalls cleanly.
- ARM64 build leg (§6.11).
- Code signing (OV/EV) when budget allows; until then, checksum verification.
- Updater (Ed25519-signed release manifest, consent-based self-update) — separate task.