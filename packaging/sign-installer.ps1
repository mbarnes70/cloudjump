<#
.SYNOPSIS
    Code-signing step for the CloudJump MSI (test-cert path today, real-cert path later).

.DESCRIPTION
    Signs the MSI given via -MsiPath (REQUIRED) with Set-AuthenticodeSignature
    (no signtool / Windows SDK dependency). Never mutates the input MSI: by
    default it writes <input-name>.signed.msi NEXT TO the input.

    Certificate resolution order:
      1. -CertThumbprint : existing cert in Cert:\CurrentUser\My
      2. -PfxPath        : import a PFX (password read from the env var named by
                           -PfxPasswordEnv; the password itself is NEVER a parameter)
      3. neither         : self-signed TEST cert "CN=CloudJump Test Signing"
                           (created once, reused afterwards)

    NOTE on verification with a self-signed test cert: the signature EXISTS and
    the signer is the expected certificate, but Status from
    Get-AuthenticodeSignature will be a trust failure (UnknownError /
    NotTrusted-family) because the test cert is untrusted. That is EXPECTED.
    Only a real (OV/EV) certificate yields Status 'Valid' on other machines.

.EXAMPLE
    # Test-cert path (default cert resolution)
    powershell -NoProfile -ExecutionPolicy Bypass -File packaging\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi

.EXAMPLE
    # Real cert by thumbprint, with RFC-3161 timestamping
    .\sign-installer.ps1 -MsiPath packaging\out\CloudJump-0.1.1-x64.msi -CertThumbprint ABCDEF... -TimestampServer http://timestamp.digicert.com
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$MsiPath,
    [string]$CertThumbprint,
    [string]$PfxPath,
    [string]$PfxPasswordEnv,
    [string]$TimestampServer,
    [string]$OutPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# --- Resolve paths -----------------------------------------------------------
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
if (-not [System.IO.Path]::IsPathRooted($MsiPath)) {
    $MsiPath = Join-Path $repoRoot $MsiPath
}
if (-not (Test-Path -LiteralPath $MsiPath)) {
    Write-Error "MSI not found: $MsiPath"
    exit 2
}
if (-not $OutPath) {
    $dir = Split-Path -Parent $MsiPath
    $name = [System.IO.Path]::GetFileNameWithoutExtension($MsiPath)
    $OutPath = Join-Path $dir "$name.signed.msi"
}

function Get-FileSha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$shaBefore = Get-FileSha256 $MsiPath
Write-Host "== BEFORE =="
Write-Host "Input : $MsiPath"
Write-Host "SHA256: $shaBefore"

# --- Certificate resolution --------------------------------------------------
$cert = $null

if ($CertThumbprint) {
    $cert = Get-ChildItem "Cert:\CurrentUser\My\$CertThumbprint" -ErrorAction SilentlyContinue
    if (-not $cert) {
        Write-Error "Certificate with thumbprint $CertThumbprint not found in Cert:\CurrentUser\My"
        exit 3
    }
    Write-Host "Using existing cert by thumbprint: $($cert.Subject) ($CertThumbprint)"
}
elseif ($PfxPath) {
    if (-not (Test-Path -LiteralPath $PfxPath)) {
        Write-Error "PFX not found: $PfxPath"
        exit 3
    }
    if (-not $PfxPasswordEnv) {
        Write-Error "-PfxPath requires -PfxPasswordEnv (name of the env var holding the PFX password). Never pass passwords as literals."
        exit 3
    }
    $pwPlain = [Environment]::GetEnvironmentVariable($PfxPasswordEnv)
    if (-not $pwPlain) {
        Write-Error "Env var '$PfxPasswordEnv' is not set (or empty). Set it to the PFX password first."
        exit 3
    }
    $pw = ConvertTo-SecureString -String $pwPlain -AsPlainText -Force
    $cert = Import-PfxCertificate -FilePath $PfxPath -CertStoreLocation Cert:\CurrentUser\My -Password $pw
    Write-Host "Imported PFX cert: $($cert.Subject) ($($cert.Thumbprint))"
}
else {
    # Self-signed TEST certificate; reuse an existing one to avoid store spam.
    $subject = "CN=CloudJump Test Signing"
    $existing = $null

    foreach ($candCert in Get-ChildItem Cert:\CurrentUser\My) {
        if ($candCert.Subject -ne $subject) {
            continue
        }
        foreach ($eku in $candCert.Extensions) {
            # Check if this EKU extension has Code Signing via the formatted output
            if ($eku.Format(0) -match "Code Signing") {
                $existing = $candCert
                break
            }
        }
        if ($existing) {
            break
        }
    }

    if ($existing) {
        $cert = $existing
        Write-Host "Reusing existing test cert: $($cert.Subject) ($($cert.Thumbprint))"
    }
    else {
        $cert = New-SelfSignedCertificate -Subject $subject -CertStoreLocation Cert:\CurrentUser\My -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3") -KeyUsage DigitalSignature -KeyExportPolicy Exportable
        if (-not $cert) {
            Write-Error "New-SelfSignedCertificate is unavailable or failed on this host. Cannot create a test signing cert -- do not fake success."
            exit 4
        }
        Write-Host "Created new self-signed test cert: $($cert.Subject) ($($cert.Thumbprint))"
    }
}

# --- Sign --------------------------------------------------------------------
# Always sign to a temp copy first (the MSI may be locked by another process).
# This also ensures we never mutate the input file.
$tmpOut = "$OutPath.tmp"
Copy-Item -LiteralPath $MsiPath -Destination $tmpOut -Force

# Sign the temp copy
$signParams = @{
    FilePath = $tmpOut
    Certificate = $cert
}
if ($TimestampServer) {
    $signParams["TimestampServer"] = $TimestampServer
}

$sigResult = Set-AuthenticodeSignature @signParams

# Verify the signature was attempted (even if trust fails for test cert)
$after = Get-AuthenticodeSignature -FilePath $tmpOut
if ($after.SignerCertificate -and $after.SignerCertificate.Thumbprint -eq $cert.Thumbprint) {
    # Signature exists and matches expected cert - rename to final location
    Move-Item -LiteralPath $tmpOut -Destination $OutPath -Force
}
else {
    Remove-Item -LiteralPath $tmpOut -Force
    if ($after.Status -eq "NotSigned") {
        Write-Error "Set-AuthenticodeSignature reported NotSigned -- signing did not take place."
    }
    else {
        Write-Error "Signature mismatch: expected cert $($cert.Thumbprint), got $($after.SignerCertificate.Thumbprint)"
    }
    exit 5
}

# --- Verify ------------------------------------------------------------------
$after = Get-AuthenticodeSignature -FilePath $OutPath
$shaAfter = Get-FileSha256 $OutPath

Write-Host ""
Write-Host "== AFTER =="
Write-Host "Output : $OutPath"
Write-Host "SHA256 : $shaAfter"
Write-Host "Signature Status : $($after.Status)"
Write-Host "Status Message   : $($after.StatusMessage)"
if ($after.SignerCertificate) {
    Write-Host "Signer           : $($after.SignerCertificate.Subject)"
    Write-Host "Signer Thumbprint: $($after.SignerCertificate.Thumbprint)"
}
else {
    Write-Error "No signer certificate present on the output -- signing failed."
    exit 6
}

Write-Host ""
Write-Host "== SUMMARY =="
Write-Host "Signed : $MsiPath"
Write-Host "  ->   : $OutPath"
Write-Host "SHA256 before: $shaBefore"
Write-Host "SHA256 after : $shaAfter"
Write-Host "Signer       : $($after.SignerCertificate.Subject) ($($after.SignerCertificate.Thumbprint))"
Write-Host "Status       : $($after.Status) ($($after.StatusMessage))"
if ($cert.Subject -eq "CN=CloudJump Test Signing") {
    Write-Host "NOTE: test (self-signed) certificate -- a trust failure status here is EXPECTED."
    Write-Host "      The signature exists and the signer matches; it will not show 'Valid' until a real OV/EV cert is used."
}

exit 0