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
    Default: packaging/out/CloudJump-<version>-x64.signed.msi
    The file MUST have a .signed.msi extension; otherwise the script fails fast.

.PARAMETER Version
    Version string (e.g., "1.0.0"). If not provided, read from src/CloudJump.App/CloudJump.App.csproj.

.PARAMETER Notes
    Release notes for the manifest.

.PARAMETER OutDir
    Output directory for manifest and signature files. Default: packaging/out/updates
    (relative to repo root).

.EXAMPLE
    # Sign the current x64 signed MSI
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/updater/sign-update.ps1

.EXAMPLE
    # Sign with explicit version
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/updater/sign-update.ps1 -Version "1.0.0"

.EXAMPLE
    # Dry-run to a temp directory
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/updater/sign-update.ps1 -OutDir "$env:TEMP\updates"
#>
[CmdletBinding()]
param(
    [string]$MsiPath,
    [string]$Version,
    [string]$Notes = "CloudJump update",
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# --- Paths --------------------------------------------------------------------
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path (Split-Path $scriptDir -Parent) -Parent  # Go up from tools/updater to repo root
$updaterKeyDir = Join-Path $repoRoot 'packaging\updater-key'
$privateKeyPath = Join-Path $updaterKeyDir 'private.pk8'
$publicKeyPath = Join-Path $updaterKeyDir 'public.pem'

# Output directory (default: packaging/out/updates)
if (-not $OutDir) {
    $outDir = Join-Path $repoRoot 'packaging\out\updates'
} elseif (-not [System.IO.Path]::IsPathRooted($OutDir)) {
    $outDir = Join-Path $repoRoot $OutDir
}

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
# EDIT 1: Default to the SIGNED MSI and fail fast if not *.signed.msi
if (-not $MsiPath) {
    $MsiPath = Join-Path $repoRoot ("packaging\out\CloudJump-{0}-x64.signed.msi" -f $Version)
} elseif (-not [System.IO.Path]::IsPathRooted($MsiPath)) {
    $MsiPath = Join-Path $repoRoot $MsiPath
}

if (-not (Test-Path -LiteralPath $MsiPath)) {
    Write-Error "MSI not found: $MsiPath"
    exit 2
}

# EDIT 1: Fail fast if file is not a .signed.msi
$msiFileName = [System.IO.Path]::GetFileName($MsiPath)
if (-not ($msiFileName -cmatch '\.signed\.msi$')) {
    Write-Error "MSI file must be a .signed.msi file. Got: $msiFileName"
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
# EDIT 2: Derive URL from the actually-hashed file's name (not hardcoded)
$msiFileNameOnly = [System.IO.Path]::GetFileName($MsiPath)
$releaseUrl = "https://github.com/mbarnes70/cloudjump/releases/download/v{0}/$msiFileNameOnly" -f $Version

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
[System.IO.File]::WriteAllText($manifestTemp, $manifestJson, [System.Text.UTF8Encoding]::new($false))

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
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, [System.Text.UTF8Encoding]::new($false))

# Write signature as raw bytes
[System.IO.File]::WriteAllBytes($sigPath, $signatureBytes)

# EDIT 4: POST-WRITE GUARD - Verify integrity before proceeding
Write-Host ""
Write-Host "Running post-write guard..."

# Re-hash the MSI and assert equality with manifest sha256
$recheckSha256 = (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLower()
if ($recheckSha256 -ne $sha256) {
    Write-Error "Post-write guard FAILED: MSI hash changed. Expected $sha256, got $recheckSha256"
    exit 7
}
Write-Host "  Re-hash matches manifest sha256: OK"

# Assert url ends with the hashed file's name
if ($releaseUrl -notmatch [regex]::Escape($msiFileNameOnly)) {
    Write-Error "Post-write guard FAILED: manifest URL '$releaseUrl' does not end with hashed file name '$msiFileNameOnly'"
    exit 7
}
Write-Host "  URL ends with hashed file name: OK"

# Run Ed25519 self-verify (:163-172 in original)
Write-Host "  Verifying Ed25519 signature..."
$verifyResult = & openssl dgst -verify $publicKeyPath -signature $sigPath $manifestPath 2>&1
if ($LASTEXITCODE -ne 0 -or -not ($verifyResult -match "Verified OK")) {
    Write-Error "Post-write guard FAILED: Ed25519 signature verification failed"
    Write-Error "Verification output: $verifyResult"
    exit 7
}
Write-Host "  Ed25519 signature verified: OK"

# --- Cleanup temp files --------------------------------------------------------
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

Write-Host ""
Write-Host "Signature verified OK"

exit 0