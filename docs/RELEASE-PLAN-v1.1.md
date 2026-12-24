# RELEASE-PLAN-v1.1 — signed-MSI-first distribution (FB-1)

Status: PLAN — remediated 2026-12-24; docs only, no builds run for this plan. The §2 sign-update.ps1 code edits already landed (`268b44d`); remaining V1.1 work is the runbook + release execution.
Evidence baseline: original plan written at HEAD `e2b548e` (cites verified 2026-12-23 on disk, incl. re-hashed artifacts and an openssl Ed25519 re-verify). REMEDIATED 2026-12-24 against audit base `a8d48fd` / HEAD `eddc24e`: every file:line cite re-verified against the live tree (trial-smoke.ps1 lines shifted after `50cfa10`; sign-update.ps1 after `268b44d`).

## 1. Current state — how v0.1.0 was built / signed / published

**Build x64** — `packaging/build-installer.ps1`, 6 steps (header :7-16): WiX restore :49-60; version from csproj :62-69 (`src/CloudJump.App/CloudJump.App.csproj:21` = `0.1.0`); publish win-x64 self-contained :71-112; harvest → `Components.wxs` :114-211; WiX build :213-221 (line :219); SHA-256 file **of the UNSIGNED MSI** :223-227.

**Build arm64** — `packaging/build-arm64-installer.ps1`, 7 steps: publish win-arm64 :106-108, harvest :149, build :246-249, SHA-256 :256-260, identity verify :262-277 (decompile; fails unless UpgradeCode `{BEE150EC-…}` + ProductCode `{7A385FDE-…}` present; pinned `Product.arm64.wxs:49-50`).

**Sign** — `packaging/sign-installer.ps1`: default input = unsigned x64 :33; output `<name>.signed.msi`, input never mutated :54-58, :134-137; cert resolution thumbprint → PFX → self-signed `CN=CloudJump Test Signing` :69-131; `Set-AuthenticodeSignature` :148; post-sign verify + hash printout :167-197. Emits **no** `.sha256` for the signed output (confirmed: none exists in `packaging/out/`).

**Manifest generation** — `tools/updater/sign-update.ps1`: default `-MsiPath` = UNSIGNED x64 :73-77 (line :74); hashes whatever file is passed :90-92; **URL hardcoded to the unsigned filename** :95; fields version/url/sha256/minVersion(`"0.1.0"` hardcoded :101)/notes :97-103; Ed25519 sign via `openssl pkeyutl` :126 (key `packaging/updater-key/private.pk8`, git-ignored `.gitignore:33`); flat write `update-manifest.json`/`.sig` :139-147; self-verify :163-172. **(SUPERSEDED — all four §2 edits implemented in `268b44d`: signed-first default :89-93, fail-fast :100-104, URL derived from the hashed filename :118-120, post-write guard :174-199; hash printout :212.)**

**Feed publish** — MANUAL gh CLI; no release script in the repo (grep: no `gh release` in docs/scripts/packaging). V1 precedent: release `v0.1.0` with 6 assets (x64+arm64 plain & signed + manifest.json/.sig), feed verified end-to-end unauthenticated (`docs/HANDOFF-2026-12-22.md:74-83`; hashes :104-111). **V1.1 asset decision (orchestrator, 2026-12-24): publish `.sha256` sidecars for the two SIGNED MSIs → 8 assets** (x64+arm64 plain & signed, 2× `.sha256`, manifest.json/.sig). Rationale: §3 tells users to verify against `.sha256` files 'published beside' the installers, but `sign-update.ps1` only prints the hash (:212) and never writes one — the §2 runbook adds the explicit write step. The V1 6-asset release had no sidecars; V1.1 closes that gap. Feed the app consumes: `src/CloudJump.App/UpdateService.cs:42-44` (`releases/latest/download/update-manifest.json`); `.sig` URL derived by filename substitution :79.

**App-side consumption** — `UpdateService.cs`: mandatory Ed25519, fail-closed :78-99 + :133-144 (embedded public key :40); required fields :105-131; schema is a SINGLE url/sha256, no platform field (`src/CloudJump.App/UpdateManifest.cs:8-16`); minVersion gate :153-163; update only if newer :165; download + SHA-256 gate :304-354 (local filename from URL :318); install `msiexec /i "<msi>" /passive /norestart` :253-259, exit codes 0/1641/3010 :273; silent failure → `null` :190-194.

**V1 manifest state (re-verified 2026-12-23):** manifest sha256 `d70891ed…` == the UNSIGNED x64 MSI on disk; signed x64 = `7c907c36…` (== HANDOFF:106); Ed25519 sig `Verified OK` (openssl re-run). → V1 feed pins UNSIGNED bytes; that is exactly what FB-1 changes (`docs/FEEDBACK-V1-TRIAL-2026-12-22.md:14-29`).

**Stale artifact:** `packaging/out/updates/0.1.0.manifest.json` (old versioned-layout leftover; hash `d8ec29a6…` SUPERSEDED, HANDOFF:111); the app never fetches it (UpdateService.cs:44,79). Do not upload.

**Identity today:** x64 ProductCode pinned `{C830BB12-8D2E-4C73-9080-8610026D47FB}` (`Product.wxs:40`, commit `fb0860d`), UpgradeCode `{70C47237-…}` (:44); arm64 `{7A385FDE-…}`/`{BEE150EC-…}`. Stale comment RESOLVED (`50cfa10`): `Product.arm64.wxs:26-28` now correctly states x64 ALSO pins its ProductCode (`{C830BB12-…}` in `Product.wxs`, commit `fb0860d`) — no V1.1 action needed.

## 2. Manifest pinning change spec (V1.1)

Goal: manifest pins the SIGNED MSI (one file per platform; as in V1 the manifest is single-file and pins x64 — arm64 stays a manual-install asset; true per-platform manifests need a src schema change, out of FB-1 scope → follow-up option). Edits — **`tools/updater/sign-update.ps1` only** (no app change needed):

1. :74 — default `-MsiPath` → `CloudJump-{0}-x64.signed.msi`; fail fast if the passed file is not `*.signed.msi`.
2. :95 — **core fix:** derive the URL from the actually-hashed file: `.../v{0}/` + `[System.IO.Path]::GetFileName($MsiPath)`. Today the template hardcodes the unsigned name, so passing `-MsiPath *.signed.msi` hashes signed bytes but publishes an unsigned URL → every updater download fails SHA-256, failing CLOSED but SILENTLY (UpdateService.cs:337-341, :190-194).
3. :101 — keep `minVersion = "0.1.0"` (any V1 install may receive V1.1).
4. NEW post-write guard: re-hash the MSI, assert equality with the manifest `sha256`, assert `url` ends with the hashed file's name — then run the existing Ed25519 verify (:163-172).

**STATUS (2026-12-24): edits 1-4 are IMPLEMENTED and verified in `268b44d`** — signed-first default + fail-fast (`sign-update.ps1:89-105`), URL derived from the hashed filename (:118-120), `minVersion` kept `"0.1.0"` (:126), post-write guard re-hash → URL-assert → Ed25519 (:174-199). Verified at commit time: manifest parse 0E; dummy signed-MSI dry-run rc=0 (URL ends with the signed name, sha256 == file hash, full guard chain OK); unsigned input fail-fast non-zero. What remains for V1.1 is the RUNBOOK below (build/sign/sidecar/manifest/publish/feed-gate), not code.

**Runbook** (orchestrator; version bump 0.1.0→0.1.1 at `CloudJump.App.csproj:21` is a src edit, orchestrator-owned): build x64 → build arm64 → sign both → **write the two signed `.sha256` sidecars explicitly** (new step; `sign-installer.ps1` prints but never writes one, and `sign-update.ps1` only prints the hash at :212 — write lowercase hex digest, certutil-compatible `<hash>  <filename>`) → `sign-update.ps1 -MsiPath <signed x64>` → verification gate (below) → **feed gate: `packaging/feed-smoke.ps1`** — downloads the manifest, verifies the Ed25519 signature, validates schema/required fields, downloads the pinned MSI and matches SHA-256; run it (including `-SelfTest`; tamper detection hash-agnostic since `ed3589b`) against the staged feed after manifest generation — pre-publish ONLY `-SelfTest` can pass (the MSI leg downloads the manifest's absolute live URL, which 404s until publish; NEVER run with default args pre-publish: the default `-FeedBase` is the live v0.1.0 feed → false PASS; details: `docs/RELEASE-RUNBOOK-v1.1.md` step 7) — and again against the live feed post-publish → **VM smoke (orchestrator-only, runbook step 9; D-35 gate — must be clean before publish)** → gh release `v0.1.1` with **8 assets** (§1 asset decision) → unauthenticated feed re-verify (HANDOFF:78-83 pattern; `feed-smoke.ps1` against the live feed is the scripted form).

**Verification gate** (proves manifest ↔ signed artifact before publish):

```powershell
$m = Get-Content packaging\out\updates\update-manifest.json -Raw | ConvertFrom-Json
$h = (Get-FileHash packaging\out\CloudJump-0.1.1-x64.signed.msi -Algorithm SHA256).Hash.ToLower()
if ($m.sha256 -ne $h)                  { throw 'manifest hash != signed MSI' }
if ($m.url -notmatch '\.signed\.msi$') { throw 'manifest URL is not the signed asset' }
openssl dgst -verify packaging\updater-key\public.pem -signature packaging\out\updates\update-manifest.sig packaging\out\updates\update-manifest.json
Get-AuthenticodeSignature packaging\out\CloudJump-0.1.1-x64.signed.msi
# signer must be CN=CloudJump Test Signing; trust-failure Status is EXPECTED (docs/SIGNING.md:48-54)
```

## 3. Release-notes template (v0.1.1)

```markdown
# CloudJump 0.1.1

**Install this file → `CloudJump-0.1.1-x64.signed.msi`** (x64 Windows) or **`CloudJump-0.1.1-arm64.signed.msi`** (ARM64 Windows). Do not install any other file from this release.

Install this file because it is the code-signed build: the digital signature lets Windows verify the installer came from CloudJump and was not modified in transit, and it is the only build the in-app updater will ever offer you. The in-app updater (Check for updates) downloads this same signed file automatically, so you only need a manual install the first time.

The plain `CloudJump-0.1.1-x64.msi` / `-arm64.msi` files are re-published for enterprise/automation paths that consume raw MSIs; they contain identical bits and the same product identity, but you never need them as a human.

Migration (one-time, only for very old builds): if you installed a CloudJump build from on or before 2026-12-21, uninstall it first from Settings → Apps — older builds had unstable product IDs and can coexist with new ones, leaving a broken mix of files. Machines that ran the 2026-12-22 or later V1 build upgrade in place with no action.

Verify before installing (optional): compare the file's SHA-256 with the `.sha256` file published beside it (`certutil -hashfile <file> SHA256`).
```

## 4. Risk list

- **R1 unsigned v0.1.0 → signed v0.1.1 upgrade: SAFE** for post-pin builds. ProductCode is pinned in source (`Product.wxs:40`) and signing never touches MSI tables (copy-only, `sign-installer.ps1:134-137`; SIGNING.md:15-16), so both families carry `{C830BB12-…}`; same UpgradeCode + higher version → `MajorUpgrade` replaces in place (`Product.wxs:50-51`); updater's `msiexec /i /passive` handles it (UpdateService.cs:253-259).
- **R2 pre-pin installs (pre-`fb0860d`):** random ProductCodes → side-by-side installs → hybrid file state (HANDOFF:66-68, :137-140). Must uninstall first; release notes repeat this (§3).
- **R3 arm64:** distinct UpgradeCode/ProductCode line (`Product.arm64.wxs:49-50`) can never collide with x64; arm64 users get no updater push from the single-file x64-pinned manifest → manual install, as V1 (HANDOFF:109).
- **R4 downgrade:** the updater never offers an older version (UpdateService.cs:165); a manual older-MSI install over a newer one is blocked by `MajorUpgrade` with "A newer version of CloudJump is already installed." (`Product.wxs:51`). Downgrade = uninstall first; document.
- **R5 feed staleness:** `releases/latest` always serves the newest release's manifest (UpdateService.cs:44) — a broken or missing V1.1 manifest breaks the updater for every V1 user. Run the §2 gate + unauthenticated post-publish check before announcing.
- **R6 hash/URL divergence** (the :95 bug) fails CLOSED but SILENTLY (UpdateService.cs:337-341, :190-194) — users just see no update. Guard #4 in §2 prevents shipping it.
- **R7 self-signed trust:** Status will not be `Valid`; SmartScreen/Defender warnings persist until a real OV/EV cert (SIGNING.md:48-54, :173-184; `sign-installer.ps1:194-197`). Signed-first ≠ warning-free; set expectations in the notes.
- **R8 stale `0.1.0.manifest.json`:** superseded (HANDOFF:111); never upload; app ignores it (UpdateService.cs:44,79).

## 5. Smoke-tool impact

- `packaging/trial-smoke.ps1` installs the **file directly, not the manifest**: mandatory `-MsiPath` param :7, WinRM copy :57, `msiexec /i … /qn /norestart` :85. It does NOT download the manifest — but as of `50cfa10` it DOES verify hashes pre-install: optional `-ExpectedSha256` (param :16; session scriptblock param :61; verification :71-79 — hashes the staged file and ABORTS before msiexec on mismatch). V1.1 action: pass `-MsiPath …\CloudJump-0.1.1-x64.signed.msi -ExpectedSha256 <sha256 of the signed MSI>`. The V1 smoke already ran on the signed MSI (HANDOFF:156-159, "9/9 PASS on v0.1.0 signed MSI").
- Hardening status (updated 2026-12-24): the pre-install SHA-256 check is NO LONGER a future task — it shipped in `50cfa10` (above). The real-feed leg (download → Ed25519 → SHA-256, which trial-smoke bypasses) now exists as `packaging/feed-smoke.ps1` (`d7d93bc`, accepted `c8446bc`; SelfTest tamper detection hash-agnostic since `ed3589b`) — see the §2 runbook feed-gate step. Its optional VM-install leg (`-InstallOnVm` :32, :257) stays orchestrator-only.
- `tools/CloudJump.SmokeCheck/smoke-check.ps1`: app boot + memory regression guard on the locally built exe (header :1-16) — not MSI/manifest-based; no change needed.