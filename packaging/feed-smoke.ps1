# feed-smoke.ps1 - Verifies the CloudJump updater feed path (download -> Ed25519 -> SHA-256)
#
# Reference: UpdateService.cs:42-44 (UPDATE_FEED_BASE pattern), :79 (SIG URL derivation),
#            :105-131 (required manifest fields: version, url, sha256, minVersion)
#            UpdateManifest.cs:10-16 (record definition)
#
# This script exercises the full feed verification pipeline:
# 1. Download update-manifest.json (handles GitHub 302 redirects with -L)
# 2. Derive and download update-manifest.sig via filename substitution (.json -> .sig)
# 3. Verify Ed25519 signature using openssl dgst -verify
# 4. Parse manifest JSON and validate required fields
# 5. Download pinned MSI and verify SHA-256 hash
# 6. Report PASS/FAIL gate result
#
# Self-test mode (-SelfTest) creates a tampered manifest copy to verify failure detection.
# Optional VM install leg (-InstallOnVm) is orchestrator-only.

param(
    [Parameter()]
    [string]$FeedBase = "https://github.com/mbarnes70/cloudjump/releases/latest/download",

    [Parameter()]
    [string]$WorkDir = "$env:TEMP\CloudJumpFeedSmoke",

    [Parameter()]
    [switch]$SkipInstall = $true,

    [Parameter()]
    [switch]$SelfTest = $false,

    [Parameter()]
    [string]$InstallOnVm = ""
)

$ErrorActionPreference = 'Stop'

# Helper: Find openssl executable
function Find-OpenSsl {
    $paths = @(
        "C:\Users\mbarn\AppData\Local\hermes\tools\git-2.56.1+1-win32-x64\usr\bin\openssl.EXE",
        "C:\Program Files\OpenSSL-Win64\bin\openssl.exe",
        "C:\Program Files\OpenSSL-Win32\bin\openssl.exe",
        "/usr/bin/openssl",
        "/usr/local/bin/openssl"
    )
    foreach ($p in $paths) {
        if (Test-Path $p) { return $p }
    }
    # Try to find in PATH
    $cmd = Get-Command openssl -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

$OpenSSL = Find-OpenSsl
if (-not $OpenSSL) {
    Write-Host "FAIL: Could not locate openssl executable"
    exit 1
}

$ManifestUrl = "$FeedBase/update-manifest.json"
$SigUrl = $ManifestUrl.Replace("update-manifest.json", "update-manifest.sig")

# Create work directory
if (-not (Test-Path $WorkDir)) {
    New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
}

# Step 1: Download update-manifest.json
Write-Host "[1] Downloading update-manifest.json..."
$ManifestPath = Join-Path $WorkDir "update-manifest.json"
curl.exe -sL "$ManifestUrl" -o "$ManifestPath"
if (-not (Test-Path $ManifestPath)) {
    Write-Host "FAIL: Could not download manifest"
    exit 1
}
$ManifestBytes = [System.IO.File]::ReadAllBytes($ManifestPath)
if ($ManifestBytes.Length -eq 0) {
    Write-Host "FAIL: Downloaded manifest is empty (likely missing -L redirect handling)"
    exit 1
}
Write-Host "PASS: Manifest downloaded ($($ManifestBytes.Length) bytes)"

# For SelfTest: create a tampered manifest copy (flip one sha256 hex char)
if ($SelfTest) {
    Write-Host "[SELFTEST] Creating tampered manifest copy..."
    $TamperedPath = Join-Path $WorkDir "update-manifest-tampered.json"
    Copy-Item $ManifestPath $TamperedPath
    # Hash-agnostic tamper: flip the FIRST hex char of the sha256 value to a
    # DIFFERENT hex char so the manifest genuinely changes, regardless of what
    # the live hash prefix happens to be (v0.1.0 "d7...", v0.1.1 unknown).
    $ManifestContent = Get-Content $TamperedPath -Raw
    if ($ManifestContent -match '"sha256":"([0-9a-fA-F])([0-9a-fA-F]+)"') {
        $FirstChar = $Matches[1]
        $RestChars = $Matches[2]
        $FirstLower = $FirstChar.ToLower()
        # Flip target: prefer 'e', but if that equals the first char (hash already
        # starts with 'e') fall back to 'd' so the flip ALWAYS changes the value.
        $FlippedChar = 'e'
        if ($FirstLower -eq 'e') { $FlippedChar = 'd' }
        $OriginalHash = $FirstChar + $RestChars
        $TamperedHash = $FlippedChar + $RestChars
        $TamperedContent = $ManifestContent -replace ('"sha256":"' + $OriginalHash + '"'), ('"sha256":"' + $TamperedHash + '"')
        if ($TamperedContent -ceq $ManifestContent) {
            # A genuine tamper must change the bytes; if it didn't the replace was a no-op.
            Write-Host "FAIL: Self-test tamper was a no-op (sha256 flip did not change manifest)"
            exit 1
        }
    } else {
        Write-Host "FAIL: Could not find sha256 field in manifest for tamper test"
        exit 1
    }
    Set-Content -Path $TamperedPath -Value $TamperedContent -NoNewline
    # Use tampered manifest for subsequent checks
    $WorkingManifest = $TamperedPath
    $WorkingManifestBytes = [System.IO.File]::ReadAllBytes($WorkingManifest)
} else {
    $WorkingManifest = $ManifestPath
    $WorkingManifestBytes = $ManifestBytes
}

# Step 2: Download signature
Write-Host "[2] Downloading signature..."
$SigPath = Join-Path $WorkDir "update-manifest.sig"
curl.exe -sL "$SigUrl" -o "$SigPath"
if (-not (Test-Path $SigPath)) {
    Write-Host "FAIL: Could not download signature"
    exit 1
}
$SigBytes = [System.IO.File]::ReadAllBytes($SigPath)
if ($SigBytes.Length -eq 0) {
    Write-Host "FAIL: Downloaded signature is empty"
    exit 1
}
Write-Host "PASS: Signature downloaded ($($SigBytes.Length) bytes)"

# Step 3: Verify Ed25519 signature
Write-Host "[3] Verifying Ed25519 signature..."
$PublicKeyPath = Join-Path $PSScriptRoot "updater-key\public.pem"
if (-not (Test-Path $PublicKeyPath)) {
    # Try parent directory (script may be in packaging/ but key in packaging/updater-key/)
    $PublicKeyPath = Join-Path (Split-Path $PSScriptRoot -Parent) "packaging\updater-key\public.pem"
}
if (-not (Test-Path $PublicKeyPath)) {
    Write-Host "FAIL: Could not find public.pem at expected location"
    exit 1
}

# Use openssl dgst -verify via temporary file for binary consistency
$VerifyTemp = Join-Path $WorkDir "verify-manifest.bin"
[System.IO.File]::WriteAllBytes($VerifyTemp, $WorkingManifestBytes)

# Run verification using Start-Process to capture exit code and output
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $OpenSSL
$psi.Arguments = "dgst -verify `"$PublicKeyPath`" -signature `"$SigPath`" `"$VerifyTemp`""
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true

$process = [System.Diagnostics.Process]::Start($psi)
$Stdout = $process.StandardOutput.ReadToEnd()
$Stderr = $process.StandardError.ReadToEnd()
$process.WaitForExit()
$VerifyExitCode = $process.ExitCode
$VerifyOutput = $Stdout + $Stderr

# Clean up temp file
Remove-Item $VerifyTemp -ErrorAction SilentlyContinue

# For non-SelfTest: check if signature verified
# For SelfTest: signature verification SHOULD fail (tampered manifest)
if ($SelfTest) {
    # Self-test: we expect signature verification to fail
    if ($VerifyExitCode -ne 0) {
        Write-Host "PASS: Signature verification correctly failed (tampered manifest)"
    } else {
        Write-Host "FAIL: Signature verification unexpectedly passed (self-test bug)"
        exit 1
    }
} else {
    # Normal mode: signature must verify
    if ($VerifyExitCode -ne 0) {
        Write-Host "FAIL: Signature verification failed"
        if ($VerifyOutput) { Write-Host "  openssl output: $VerifyOutput" }
        exit 1
    }
    if ($VerifyOutput -notmatch "Verified OK") {
        Write-Host "FAIL: Signature verification output unexpected: $VerifyOutput"
        exit 1
    }
    Write-Host "PASS: Ed25519 signature verified"
}

# Step 4: Parse manifest and validate required fields
Write-Host "[4] Parsing manifest..."
$ManifestJson = Get-Content $WorkingManifest -Raw
try {
    $Manifest = $ManifestJson | ConvertFrom-Json
} catch {
    Write-Host "FAIL: Could not parse manifest JSON: $_"
    exit 1
}

$MissingFields = @()
if (-not $Manifest.version) { $MissingFields += "version" }
if (-not $Manifest.url) { $MissingFields += "url" }
if (-not $Manifest.sha256) { $MissingFields += "sha256" }
if (-not $Manifest.minVersion) { $MissingFields += "minVersion" }

if ($MissingFields.Count -gt 0) {
    Write-Host "FAIL: Missing required fields: $($MissingFields -join ', ')"
    exit 1
}
Write-Host "PASS: Manifest has all required fields (version=$($Manifest.version), url=$($Manifest.url))"

# Step 5: Download pinned asset and verify SHA-256
Write-Host "[5] Downloading pinned asset..."
$MsiUrl = $Manifest.url
$MsiPath = Join-Path $WorkDir (Split-Path $MsiUrl -Leaf)
curl.exe -sL "$MsiUrl" -o "$MsiPath"
if (-not (Test-Path $MsiPath -PathType Leaf)) {
    Write-Host "FAIL: Could not download MSI from $($Manifest.url)"
    exit 1
}

Write-Host "[6] Computing SHA-256 hash..."
$ActualSha256 = (Get-FileHash -Path $MsiPath -Algorithm SHA256).Hash
$ExpectedSha256 = $Manifest.sha256.ToLower()
$ActualSha256Norm = $ActualSha256.ToLower()

# Step 6: Final gate result
if ($SelfTest) {
    # Self-test: we flipped the sha256 value's first hex char, so hashes should NOT match
    if ($ActualSha256Norm -ne $ExpectedSha256) {
        Write-Host "FEED-GATE: FAIL (self-test correctly caught tampered manifest)"
        Write-Host "GATE: PASS (self-test verified tampering detection works)"
        exit 0
    } else {
        Write-Host "FEED-GATE: FAIL (self-test FAILED - tampering not detected!)"
        exit 1
    }
}

# Normal mode: hashes must match
if ($ActualSha256Norm -ne $ExpectedSha256) {
    Write-Host "FAIL: SHA-256 mismatch"
    Write-Host "  Expected: $ExpectedSha256"
    Write-Host "  Actual:   $ActualSha256Norm"
    exit 1
}
Write-Host "PASS: SHA-256 verified ($ActualSha256Norm)"
Write-Host "FEED-GATE: PASS"

# Leg 2: Optional VM install (orchestrator-only)
if ($InstallOnVm -and -not $SkipInstall) {
    Write-Host ""
    Write-Host "=== VM INSTALL LEG (orchestrator-only) ==="
    Write-Host "This feature requires orchestrator-level VM access."
    Write-Host "To run manually: packaging\trial-smoke.ps1 -MsiPath `"$MsiPath`" -ExpectedSha256 `"$ExpectedSha256`""
    if ($InstallOnVm) {
        Write-Host "Target VM: $InstallOnVm"
    }
    # Do NOT execute - just indicate what would happen
    Write-Host "Skipping VM installation (worker mode)."
} else {
    Write-Host ""
    Write-Host "Install skipped (use -SkipInstall:`$false -InstallOnVm <ip> to enable VM install leg)"
}