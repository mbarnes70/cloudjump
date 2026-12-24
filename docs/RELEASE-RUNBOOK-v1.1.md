# RELEASE-RUNBOOK-v1.1 — CloudJump 0.1.1 MSI build + sign + gate

**Status:** PREPARED 2026-12-24, awaiting T6b (t_3162266a) landing.
**Owner:** orchestrator (VM/live-run + signing + publish are orchestrator-only).
**Source plan:** `docs/RELEASE-PLAN-v1.1.md` (signed-MSI-first, FB-1).
**Prereqs verified 2026-12-24:** updater key `packaging/updater-key/private.pk8`
present (git-ignored, `.gitignore:33`); WiX 5.0.2 restorable via
`packaging/dotnet-tools.json`; `packaging/feed-smoke.ps1` committed (`d7d93bc`).
Version bumped 0.1.0 → **0.1.1** at `src/CloudJump.App/CloudJump.App.csproj:21`.

## Gate before starting
- [ ] T6b committed; working tree clean (except this runbook).
- [ ] `dotnet build CloudJump.slnx -c Release` GREEN.
- [ ] `dotnet test CloudJump.slnx -c Release` all green (baseline 1050 + T6b new tests).
- [ ] User sign-off on ship-gate (D-02) OR explicit go for a test build.

## Sequence (x64 is the signed/published platform; arm64 is manual-install asset)

1. **Build x64 MSI (unsigned):**
   `pwsh packaging/build-installer.ps1 -Configuration Release`
   → `packaging/out/CloudJump-0.1.1-x64.msi` + `.sha256` of the UNSIGNED msi.
2. **Build arm64 MSI (unsigned):**
   `pwsh packaging/build-arm64-installer.ps1`
   → `packaging/out/CloudJump-0.1.1-arm64.msi` + `.sha256`.
3. **Sign both:**
   `pwsh packaging/sign-installer.ps1` (x64, self-signed `CN=CloudJump Test Signing`)
   → `CloudJump-0.1.1-x64.signed.msi`
   `pwsh packaging/sign-installer.ps1 -MsiPath packaging/out/CloudJump-0.1.1-arm64.msi`
   → `CloudJump-0.1.1-arm64.signed.msi`
4. **Write signed `.sha256` sidecars explicitly** (plan §1 asset decision; the
   sign script prints but never writes one). Lowercase hex, certutil-compatible
   `<hash>  <filename>`:
   `certutil -hashfile <signed.msi> SHA256` → write `<hash>  <filename>` to
   `<signed.msi>.sha256` for BOTH signed MSIs.
5. **Generate + sign the manifest (pins the SIGNED x64 MSI):**
   `pwsh tools/updater/sign-update.ps1 -MsiPath packaging/out/CloudJump-0.1.1-x64.signed.msi`
   (signed-first default since `268b44d`; URL derived from the hashed filename;
   post-write guard re-hash → URL-assert → Ed25519).
6. **Verification gate** (plan §2): manifest sha256 == signed MSI hash; manifest
   URL ends `.signed.msi`; `openssl dgst -verify` on the `.sig`;
   `Get-AuthenticodeSignature` shows `CN=CloudJump Test Signing` (trust-failure
   Status is EXPECTED — self-signed, `docs/SIGNING.md:48-54`).
7. **Feed gate (staged):** `pwsh packaging/feed-smoke.ps1` (incl. `-SelfTest`)
   against the staged feed.
8. **Assemble 8 assets** (plan §1): x64+arm64 plain & signed (4) + 2× signed
   `.sha256` + `update-manifest.json` + `update-manifest.sig`.
9. **VM smoke (orchestrator-only):** install the SIGNED x64 MSI on VM
   192.168.5.79 via `packaging/trial-smoke.ps1 -MsiPath <signed> -ExpectedSha256 <hash>`;
   run boot/PTT/kill-switch spot checks. Confirm clean uninstall (FB-9 regression:
   no lingering process, no reboot prompt).
10. **Publish (orchestrator, after user go):** `gh release create v0.1.1` with the
    8 assets; unauthenticated feed re-verify (`feed-smoke.ps1` against live feed).

## Release notes
Use the template in `docs/RELEASE-PLAN-v1.1.md` §3 ("Install this file → signed.msi").

## Rollback
If the gate fails at any step, DO NOT publish. The v0.1.0 feed stays live and
untouched; fix, rebuild, re-gate. The updater never offers a downgrade, so a
bad v0.1.1 manifest must be caught pre-publish (steps 6-7 are the catch).