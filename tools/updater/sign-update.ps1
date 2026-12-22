#Requires -Version 5.1
<#
.SYNOPSIS
    RELEASE SIGNER: Creates a signed manifest for update distribution.

.DESCRIPTION
    For a given MSI path and version, this script:
    1. Computes the MSI's SHA-256 hash
    2. Builds the manifest JSON with version, URL, SHA256, minVersion, and notes
    3. Signs the manifest with Ed25519 (private key: packaging/updater-key/private.pk8)
    4. Writes update-manifest.json and update-manifest.sig to packaging/out/updates/ (FLAT structure)

.PARAMETER MsiPath
    Path to the MSI file. If relative, interpreted relative to repo root.
    Default: packaging/out/CloudJump-<version>-x64.msi

.PARAMETER Version
    Version string (e.g., "1.0.0"). If not provided, read from src/CloudJump.App/CloudJump.App.csproj.

.PARAMETER Notes
    Release notes for the manifest.

.EXAMPLE
    # Sign the current x64 MSI
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/updater/sign-update.ps1

.EXAMPLE
    # Sign with explicit version
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/updater/sign-update.ps1 -Version "1.0.0"
#>
[CmdletBinding()]
param(
    [string]$MsiPath,
    [string]$Version,
    [string]$Notes = "CloudJump update"
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# --- Paths --------------------------------------------------------------------
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path (Split-Path $scriptDir -Parent) -Parent  # Go up from tools/updater to repo root
$updaterKeyDir = Join-Path $repoRoot 'packaging\updater-key'
$privateKeyPath = Join-Path $updaterKeyDir 'private.pk8'
$publicKeyPath = Join-Path $updaterKeyDir 'public.pem'
# Output directory for FLAT asset structure (no version subdirectory)
$outDir = Join-Path $repoRoot 'packaging\out\updates'

# Ensure output directory exists
if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

# --- Determine version ---------------------------------------------------------
if (-not $Version) {
    # Read version from project file
    $appCsproj = Join-Path $repoRoot 'src\CloudJump.App\CloudJump.App.csproj'
    if (-not (Test-Path $appCsproj)) {
        Write-Error "Cannot find version: no Version param and $appCsproj not found"
        exit 1
    }
    [xml]$csprojXml = Get-Content -Path $appCsproj -Raw
    $versionNode = $csprojXml.SelectSingleNode('//Version')
    if ($null -eq $versionNode) {
        Write-Error "No <Version> element found in $appCsproj"
        exit 1
    }
    $Version = $versionNode.InnerText.Trim()
}

# --- Determine MSI path --------------------------------------------------------
if (-not $MsiPath) {
    $MsiPath = Join-Path $repoRoot ("packaging\out\CloudJump-{0}-x64.msi" -f $Version)
} elseif (-not [System.IO.Path]::IsPathRooted($MsiPath)) {
    $MsiPath = Join-Path $repoRoot $MsiPath
}

if (-not (Test-Path -LiteralPath $MsiPath)) {
    Write-Error "MSI not found: $MsiPath"
    exit 2
}

# --- Verify private key exists -------------------------------------------------
if (-not (Test-Path -LiteralPath $privateKeyPath)) {
    Write-Error "Private key not found: $privateKeyPath. Run: openssl genpkey -algorithm ED25519 -out $privateKeyPath"
    exit 3
}

# --- Compute SHA-256 of MSI ----------------------------------------------------
$sha256 = (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLower()
Write-Host "MSI SHA-256: $sha256"

# --- Build manifest JSON -------------------------------------------------------
$releaseUrl = "https://github.com/mbarnes70/cloudjump/releases/download/v{0}/CloudJump-{0}-x64.msi" -f $Version

$manifest = [Ordered]@{
    version    = $Version
    url        = $releaseUrl
    sha256     = $sha256
    minVersion = "0.1.0"
    notes      = $Notes
}

# Convert to compact JSON (no indentation, single line for consistent signing)
$manifestJson = $manifest | ConvertTo-Json -Compress
$manifestBytes = [System.Text.Encoding]::UTF8.GetBytes($manifestJson)

# --- Sign with Ed25519 ---------------------------------------------------------
# Use openssl to sign the manifest bytes
$sigOutput = Join-Path $env:TEMP "manifest.sig.tmp"

# Write manifest to temp file for signing
$manifestTemp = Join-Path $env:TEMP "manifest.json.tmp"
[System.IO.File]::WriteAllText($manifestTemp, $manifestJson, [System.Text.Encoding]::UTF8)

# Sign using openssl: ed25519 private key, sign the manifest file
$signResult = & openssl pkey -in $privateKeyPath -pubin -text 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to read private key"
    exit 4
}

# Use ed25519 signing via openssl pkeyutl
# Ed25519 signs the raw input directly (no digest option needed)
& openssl pkeyutl -sign -inkey $privateKeyPath -in $manifestTemp -out $sigOutput
if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to sign manifest"
    exit 5
}

# Read the 64-byte signature
$signatureBytes = [System.IO.File]::ReadAllBytes($sigOutput)
if ($signatureBytes.Length -ne 64) {
    Write-Error "Unexpected signature length: $($signatureBytes.Length) bytes (expected 64)"
    exit 6
}

# --- Write manifest and signature (FLAT structure: update-manifest.json + .sig) ---
$manifestPath = Join-Path $outDir "update-manifest.json"
$sigPath = Join-Path $outDir "update-manifest.sig"

# Write manifest as UTF-8 text
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, [System.Text.Encoding]::UTF8)

# Write signature as raw bytes
[System.IO.File]::WriteAllBytes($sigPath, $signatureBytes)

# --- Cleanup temp files -------------------------------------------------------
Remove-Item -Path $manifestTemp -Force -ErrorAction SilentlyContinue
Remove-Item -Path $sigOutput -Force -ErrorAction SilentlyContinue

# --- Output summary ------------------------------------------------------------
Write-Host ""
Write-Host "== Summary =="
Write-Host "Version     : $Version"
Write-Host "MSI         : $MsiPath"
Write-Host "SHA-256     : $sha256"
Write-Host "Manifest    : $manifestPath"
Write-Host "Signature   : $sigPath"
Write-Host "Public key  : $publicKeyPath"

# Verify signature (optional sanity check)
Write-Host ""
Write-Host "Verifying signature..."
$verifyResult = & openssl dgst -verify $publicKeyPath -signature $sigPath $manifestPath 2>&1
if ($LASTEXITCODE -eq 0 -and $verifyResult -match "Verified OK") {
    Write-Host "Signature verified OK"
} else {
    Write-Host "Signature verification output: $verifyResult"
    Write-Warning "Signature verification returned non-OK status"
}

exit 0