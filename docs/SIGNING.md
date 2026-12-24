# CloudJump MSI — Code Signing

## Current State

The production installer (`packaging/out/CloudJump-0.1.1-x64.msi`) is **unsigned**.
This document describes the signing infrastructure added in Phase 5.

---

## The Signing Script

`packaging/sign-installer.ps1` performs the signing step using only built-in
PowerShell cmdlets — **no signtool.exe or Windows SDK dependency** required.

It always writes to a **copy**; the original MSI is never mutated (the default
output path is `<input-name>.signed.msi` beside the input).

### Parameters

| Parameter | Required | Default | Description |
|---|---|---|---|
| `-MsiPath` | **Yes** | — (no default; bare invocation fails with a MissingParameter error) | Path to the MSI to sign |
| `-CertThumbprint` | Conditional | — | Thumbprint of an existing cert in `Cert:\CurrentUser\My` |
| `-PfxPath` | Conditional | — | File path to a PFX file containing a real certificate |
| `-PfxPasswordEnv` | Conditional with PfxPath | — | Name of the env var holding the PFX password (read at runtime) |
| `-TimestampServer` | No | — (skipped) | RFC 3161 timestamp server URL (e.g. `http://timestamp.digicert.com`) |
| `-OutPath` | No | `<name>.signed.msi` beside input | Destination signed MSI |

### Certificate Resolution Order

1. **`-CertThumbprint`** → use that existing cert directly.
2. **`-PfxPath`** (with `-PfxPasswordEnv`) → import the PFX into
   `Cert:\CurrentUser\My`, then sign. The password is read from the named env
   var; it is **never passed as a parameter or literal**.
3. **Neither provided** → create/find a self-signed **test** cert:
   - Reuses an existing cert whose subject is `"CN=CloudJump Test Signing"`
     and which has the code-signing EKU (`1.3.6.1.5.5.7.3.3`). This prevents
     store spam on repeated runs.
   - Creates one via `New-SelfSignedCertificate` if none exists.
   - Does **not** export a separate PFX — stays in the cert store for reuse.
   - If `New-SelfSignedCertificate` fails/is unavailable, the script errors out
     explicitly rather than faking success.

### Signature Verification

After signing, `Get-AuthenticodeSignature` is called on the output:

- For a **test (self-signed)** cert: the signature exists, the signer matches,
  but Status will be a trust-family error (`UnknownError`, `HashMismatch`, etc.).
  This is **expected** because no root trusts this cert. The key acceptance
  criteria are:
  1. A signer certificate is present.
  2. Its thumbprint matches the cert we resolved.
  3. The SHA-256 hash changes after signing (proves work happened).

- For a **real OV/EV** cert: Status should be `Valid` on any Win11 machine
  (since EV/OV roots ship pre-installed).

---

## Test-Certificate Path

### How to Run

```powershell
cd C:\Users\mbarn\cloudjump
powershell -NoProfile -ExecutionPolicy Bypass -File packaging\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi
```

`-MsiPath` is **required** — a bare invocation (no args) fails immediately with a
PowerShell MissingParameter error and signs nothing. Certificate resolution
falls through to the test-cert path automatically when no cert parameters are given.

### What "Success" Means

With the untrusted test cert, **do not expect `Status == Valid`**. Success means:

- Exit code `0`.
- A `.signed.msi` file exists beside the input.
- The `Signer` printed by the script matches `"CN=CloudJump Test Signing"`.
- The BEFORE and AFTER SHA-256 lines differ.

To inspect further:

```powershell
Get-AuthenticodeSignature .\packaging\out\CloudJump-0.1.1-x64.signed.msi
```

### Where the Cert Lives

The test cert sits in `Cert:\CurrentUser\My`. If you want to remove it:

```powershell
$subject = "CN=CloudJump Test Signing"
Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $subject } | Remove-Item
```

### Optional PFX Export

If you need a portable copy of the test PFX outside the repo:

```powershell
$password = ConvertTo-SecureString -String "" -AsPlainText -Force
Export-PfxCertificate -Cert (Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq 'CN=CloudJump Test Signing' } | Select-Object -First 1) `
    -FilePath "$env:LOCALAPPDATA\CloudJump\signing\cloudjump-test.pfx" -Password $password
```

The intended home for such a PFX is `%LOCALAPPDATA%\CloudJump\signing\` — **outside
the repository**.

---

## Real-Certificate Path (OV / EV)

When a purchase decision lands, there are two ways to feed the cert to this
script.

### Option A: Import from PFX + Env Var (CI-friendly)

```powershell
$pfxPassword = Read-Host "Enter PFX password" -AsSecureString
$pfxPasswordBytes = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($pfxPassword)
$pfxPasswordPlain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pfxPasswordBytes)
[System.Environment]::SetEnvironmentVariable("CJ_PFX_PASS", $pfxPasswordPlain, "User")

.\packaging\sign-installer.ps1 `
    -MsiPath packaging\out\CloudJump-0.1.1-x64.msi `
    -PfxPath ".\cloudjump-release.pfx" `
    -PfxPasswordEnv "CJ_PFX_PASS"
```

### Option B: Pre-imported Cert by Thumbprint

```powershell
# First install the vendor's PKI utility to place the cert in the store
certutil -user -p <vendor-pass> -importpfx ".\cloudjump-release.pfx"

# Then sign
.\packaging\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi -CertThumbprint ABCDEF0123456789...
```

### Timestamp Server

Always use `-TimestampServer` with a real cert. Recommended servers:

| Vendor | URL |
|---|---|
| DigiCert | `http://timestamp.digicert.com` |
| GlobalSign | `http://timestamp.globalsign.com/tsa/r45standard` |
| Sectigo | `http://timestamp.sectigo.com` (TLS variant: `https://ts.ssl.com`) |

Use only a **production** TSA endpoint from a trusted CA. Do not use test
endpoints (e.g. `lacuna.entrust.net/otest/ts` — note the `otest` path — which
is Entrust's test TSA); signatures timestamped by a test TSA are not
trust-valid in production.

Example:

```powershell
.\packaging\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi -CertThumbprint ... -TimestampServer http://timestamp.digicert.com
```

### Why Timestamping Matters

A cryptographic timestamp proves the signature existed **at a specific time**,
even if the signing certificate later expires. Without timestamping:

1. You release a signed MSI today.
2. Your OV cert expires in 2 years.
3. Future users see **"This app has been blocked"** or **"Untrusted publisher"**
   even though the signature was valid when created.

RFC 3161 timestamp servers act as a trusted third-party oracle and embed the
signature into their own chain of trust.

### Trust on Other Machines

An OV/EV-signed MSI from a Microsoft-trusted CA will show:

- `Status: Valid`
- `NotTrusted`: no flag
- Publisher name visible in Explorer Properties

Test certs cannot achieve this without installing the test root to every machine's
 Trusted Root store — impractical for distribution. That is why the test-path
produces untrusted signatures by design, and why a purchased cert is needed for
real distribution.

---

## Pipeline Integration (Future)

After the installer build, the signing step slots between
`build-installer.ps1` and artifact upload/staging:

```
packaging/build-installer.ps1         # produces CloudJump-0.1.1-x64.msi
      ↓
packaging/sign-installer.ps1          # signs it → CloudJump-0.1.1-x64.signed.msi
      ↓
artifact upload / staging publish
```

No wiring happens tonight. This is a describe-only section to record the plan.
A future task would update the CI config (GitHub Actions, Jenkins, whatever is
used) to invoke the signing script after the MSI build and before artifact
promotion.

---

## Security Notes

### Passwords via Environment Variables Only

All certificate passwords are read from **named environment variables**, never
as parameters, literals, or command-line arguments. This avoids leaking secrets
through process listings, shell history, or log files.

```
-PfxPasswordEnv CJ_PFX_PASS       ← reads env var named CJ_PFX_PASS
                                  ← NEVER -PfxPassword "actual-password-here"
```

### Never Commit Certificates

PFX files, certificates, private keys, and password materials **must never** live
in the repository.

- Developer machines: keep test certs in `Cert:\CurrentUser\My`.
- CI environments: store the PFX in a secrets manager (Vault, GitHub Secrets,
  AWS Secrets Manager), decrypt at runtime into a temp path, set an env var
  pointing to the password, then delete both the temp file and env var when done.

### Sketch for CI Secret Handling

```yaml
# Example conceptual pipeline step (NOT wired in tonight):
- name: Sign MSI
  env:
    PFX_SECRET_PATH: ${{ secrets.CLOUDJUMP_PFX }}
    PFX_PASSWORD: ${{ secrets.CLOUDJUMP_PFX_PASS }}
  run: |
    echo "$PFX_SECRET_PATH" > /tmp/cj-release.pfx.b64
    base64 -d /tmp/cj-release.pfx.b64 > /tmp/cj-release.pfx
    export CJ_PFX_PASS="$PFX_PASSWORD"
    ./packaging/sign-installer.ps1 -MsiPath packaging/out/CloudJump-0.1.1-x64.msi -PfxPath /tmp/cj-release.pfx -PfxPasswordEnv CJ_PFX_PASS
    rm -f /tmp/cj-release.pfx
```

The same principle applies here: password is in an env var, never inline.

---

## Quick Reference

### Test cert (today)

```powershell
.\packaging\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi
# Output: .\packaging\out\CloudJump-0.1.1-x64.signed.msi
```

### Re-run (idempotent — reuses test cert)

```powershell
.\packaging\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi
# Uses the existing CloudJump Test Signing cert. No duplicate created.
```

### Verify signature

```powershell
Get-AuthenticodeSignature .\packaging\out\CloudJump-0.1.1-x64.signed.msi
```

### Clean up test cert

```powershell
Get-ChildItem Cert:\CurrentUser\My |
    Where-Object { $_.Subject -eq 'CN=CloudJump Test Signing' } |
    Remove-Item
```
