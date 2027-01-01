#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the CloudJump per-user MSI (WiX v5) and its SHA-256 checksums file.

.DESCRIPTION
    Full pipeline (DESIGN.md section 6.11):
      1. dotnet tool restore        (WiX v5 CLI from packaging/dotnet-tools.json)
      2. read <Version> from src/CloudJump.App/CloudJump.App.csproj  (single source of truth)
      2b. compute the per-version ProductCode:
          SHA256("cloudjump-x64-productcode-<Version>") -> GUID, passed to WiX
          as -d ProductCode=... so the ProductCode DETERMINISTIC-ALLY changes
          with each version. This is what enables in-place major upgrades:
          same UpgradeCode (stable) + higher ProductVersion -> a DIFFERENT
          ProductCode, so the MSI engine performs a MajorUpgrade instead of
          failing with error 1638 ("another version of this product is
          already installed") (RM-PACKAGING).
      3. dotnet publish CloudJump.App (win-x64, self-contained) -> packaging/out/publish
      3b. stage the pinned whisper.cpp server (FB-16b-A; x64 only; the
          pinned asset is x64-only, so build-arm64-installer.ps1 has no such
          step and arm64 installs keep the download path, D-40):
          download the pinned ZIP, verify SHA-256 + exact size against the
          catalog constants in src/CloudJump.Voice/WhisperServerCatalog.cs
          (fail-closed), extract the runtime set (all *.dll +
          whisper-server.exe, best CPU dispatch) under publish\whisper\
          - harvested like any other publish file, so MSI uninstall removes
          it (model files under %LOCALAPPDATA% are out of scope).
      4. harvest publish output    -> packaging/out/Components.wxs
         (one component per file; stable GUIDs derived from relative paths so
          rebuilds keep stable component identities for upgrade/repair)
      5. dotnet wix build          -> packaging/out/CloudJump-<ver>-x64.msi
      6. verify MSI identity: decompile + confirm the per-version ProductCode
         AND the stable UpgradeCode landed in the Property table (fail-closed)
      7. SHA-256 checksums         -> packaging/out/CloudJump-<ver>-x64.msi.sha256
         (sha256sum-compatible: "<hash>  <filename>")

    No admin rights are required for any step: WiX runs as a user-level dotnet
    local tool, the NuGet cache is user-level, and the MSI itself installs
    per-user (see Product.wxs).

.PARAMETER Configuration
    Debug or Release (default: Release).

.PARAMETER SkipPublish
    Reuse the existing packaging/out/publish output (skip step 3).

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File packaging\build-installer.ps1
#>
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$SkipPublish
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$packagingDir  = $PSScriptRoot
$repoRoot      = Split-Path -Parent $packagingDir
$appCsproj     = Join-Path $repoRoot 'src\CloudJump.App\CloudJump.App.csproj'
$outDir        = Join-Path $packagingDir 'out'
$publishDir    = Join-Path $outDir 'publish'
$componentsWxs = Join-Path $outDir 'Components.wxs'

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# --- 1. WiX v5 CLI (local tool manifest; user-level, no admin) --------------
Write-Host '[1/7] Restoring WiX toolset (packaging/dotnet-tools.json)...'
Push-Location $packagingDir
try {
    & dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'dotnet tool restore failed' }
    # WiX UI extension: cached in packaging/.wix (gitignored). The version
    # must match the WiX CLI major (5.x for this v5 line). 'add' is
    # idempotent - safe to run on every build (needed on fresh checkouts).
    & dotnet wix extension add WixToolset.UI.wixext/5.0.2
    if ($LASTEXITCODE -ne 0) { throw 'dotnet wix extension add failed' }
} finally { Pop-Location }

# --- 2. Product version: single source of truth ------------------------------
Write-Host '[2/7] Reading product version...'
[xml]$csprojXml = Get-Content -Path $appCsproj -Raw
$versionNode = $csprojXml.SelectSingleNode('//Version')
if ($null -eq $versionNode) { throw "No <Version> element found in $appCsproj" }
$version = $versionNode.InnerText.Trim()
if (-not $version) { throw '<Version> in the app csproj is empty' }
Write-Host "      version = $version"

# --- 2b. Deterministic per-version ProductCode -------------------------------
# A ProductCode that varies with the version is REQUIRED for in-place major
# upgrades (RM-PACKAGING): the same UpgradeCode + higher ProductVersion must
# produce a DIFFERENT ProductCode or the MSI engine rejects the upgrade with
# error 1638 ("another version of this product is already installed").
# Derived like every other stable GUID here: first 16 bytes of
# SHA256("cloudjump-x64-productcode-<version>") in GUID form.
function New-StableGuid {
    param([string]$Text)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Text.ToLowerInvariant()))
    } finally {
        $sha.Dispose()
    }
    $hex = -join ($hash[0..15] | ForEach-Object { $_.ToString('x2') })
    '{0}-{1}-{2}-{3}-{4}' -f $hex.Substring(0, 8), $hex.Substring(8, 4), $hex.Substring(12, 4), `
        $hex.Substring(16, 4), $hex.Substring(20, 12)
}
$productCode = New-StableGuid "cloudjump-x64-productcode-$version"
Write-Host "      productCode = $productCode"

# --- 3. Publish ---------------------------------------------------------------
if (-not $SkipPublish) {
    Write-Host "[3/7] Publishing CloudJump.App ($Configuration, win-x64, self-contained)..."
    if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
    & dotnet publish $appCsproj -c $Configuration -r win-x64 --self-contained true -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

    # dotnet publish does NOT copy the WinUI compiled-XAML artifacts into the -o
    # output: the .xbf files (App.xaml / MainWindow.xaml compiled to binary) and
    # the app's resource index (.pri). A normal build produces them in the build
    # output dir, but publish leaves them behind. Without them, at runtime
    # Application.LoadComponent("ms-appx:///MainWindow.xaml") cannot resolve the
    # compiled XAML and the app crashes on launch with XamlParseException. Copy
    # them from the build output so the harvested MSI ships a working app.
    $appName     = [System.IO.Path]::GetFileNameWithoutExtension($appCsproj)
    $appPriName  = "$appName.pri"
    $msbArgs     = @($appCsproj, '-nologo', '-getProperty:TargetDir',
                     "-p:Configuration=$Configuration", '-p:RuntimeIdentifier=win-x64',
                     '-p:SelfContained=true')
    $buildOutDir = (& dotnet msbuild @msbArgs 2>$null | Select-Object -Last 1)
    if ($null -eq $buildOutDir) { $buildOutDir = '' }
    $buildOutDir = $buildOutDir.Trim()
    if (-not $buildOutDir -or -not (Test-Path $buildOutDir)) {
        throw "Could not locate build output dir (TargetDir) containing $appPriName"
    }
    $xbfFiles   = @(Get-ChildItem -Path $buildOutDir -Filter '*.xbf' -File)
    if ($xbfFiles.Count -eq 0) { throw "No .xbf compiled-XAML files found in $buildOutDir" }
    $appPriPath = [System.IO.Path]::Combine($buildOutDir, $appPriName)
    if (-not (Test-Path $appPriPath)) { throw "App resource index not found: $appPriPath" }
    foreach ($f in $xbfFiles) { Copy-Item $f.FullName -Destination $publishDir -Force }
    Copy-Item $appPriPath -Destination $publishDir -Force
    $copiedNames = @($xbfFiles.Name) + $appPriName
    foreach ($name in $copiedNames) {
        if (-not (Test-Path (Join-Path $publishDir $name))) {
            throw "XAML artifact missing from publish after copy: $name"
        }
    }
    Write-Host ('      copied WinUI XAML artifacts to publish: ' + ($copiedNames -join ', '))
} else {
    Write-Host '[3/7] Skipping publish (-SkipPublish).'
    if (-not (Test-Path $publishDir)) { throw "publish output not found: $publishDir (run without -SkipPublish)" }
}

# --- 3b. Stage bundled whisper server (FB-16b-A; x64 only, D-40) --------------
# Download the pinned whisper.cpp release ZIP, verify SHA-256 + exact size
# against the LIVE asset before trusting the pin (fail-closed: a mismatched
# asset aborts the build instead of shipping a broken MSI), and extract the
# runtime set (all *.dll + whisper-server.exe - best CPU dispatch, one pinned
# asset per the proposal recommendation) under whisper\ in the publish output.
# The harvest step below picks it up with stable GUIDs, so MSI uninstall
# removes it. The arm64 installer (build-arm64-installer.ps1) has no such
# step: the pinned asset is x64-only, and arm64 installs keep the existing
# download path. Runs even with -SkipPublish so a reused publish dir always
# carries the bundle.
Write-Host "      staging bundled whisper server (FB-16b-A; x64 only; arm64 keeps the download path, D-40)..."
$catalogCs   = Join-Path $repoRoot 'src\CloudJump.Voice\WhisperServerCatalog.cs'
$catalogText = Get-Content -Raw $catalogCs
if ($catalogText -notmatch 'ServerSha256\s*=\s*"([0-9a-f]{64})"') {
    throw 'Could not read pinned SHA-256 from WhisperServerCatalog.cs'
}
$whisperSha = $Matches[1]
if ($catalogText -notmatch 'ServerDownloadUrl\s*=\s*"([^"]+)"') {
    throw 'Could not read download URL from WhisperServerCatalog.cs'
}
$whisperUrl = $Matches[1]
if ($catalogText -notmatch 'ServerSizeBytes\s*=\s*(\d[\d_]*)') {
    throw 'Could not read pinned size from WhisperServerCatalog.cs'
}
$whisperSize = [long]($Matches[1] -replace '_', '')

$whisperZip    = Join-Path $outDir 'whisper-bin-x64.zip'
$whisperTarget = Join-Path $publishDir 'whisper'
$whisperExe    = Join-Path $whisperTarget 'whisper-server.exe'

# Download, but skip when a hash-verified cache already sits in out/.
# (The gate below re-verifies cached files too, so a stale cache never passes.)
if (-not (Test-Path $whisperZip)) {
    Write-Host "      downloading $whisperUrl ..."
    Invoke-WebRequest -Uri $whisperUrl -OutFile $whisperZip -UseBasicParsing
}

# Fail-closed gate against the LIVE asset: SHA-256 + exact size.
$liveHash = (Get-FileHash -Path $whisperZip -Algorithm SHA256).Hash.ToLowerInvariant()
$liveSize = (Get-Item $whisperZip).Length
if ($liveHash -ne $whisperSha) {
    throw "whisper ZIP SHA-256 mismatch: live $liveHash vs pinned $whisperSha - aborting"
}
if ($liveSize -ne $whisperSize) {
    throw "whisper ZIP size mismatch: live $liveSize vs pinned $whisperSize - aborting"
}
Write-Host "      pinned asset verified (sha256 $whisperSha, $liveSize bytes)"

# Extract the runtime set. The ZIP keeps every file under a single leading
# Release/ segment (the downloader in WhisperServerDownloader strips the same
# prefix); take all *.dll + whisper-server.exe, skip the 25 tool exes and
# subdirectories.
if (Test-Path $whisperTarget) { Remove-Item -Recurse -Force $whisperTarget }
New-Item -ItemType Directory -Force -Path $whisperTarget | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($whisperZip)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName.EndsWith('/')) { continue }
        $parts = $entry.FullName -split '/'
        if ($parts.Count -ne 2 -or $parts[0] -ine 'Release') {
            throw "Unexpected layout in whisper ZIP: $($entry.FullName) (expected single-level Release/<file>)"
        }
        $name = $parts[1]
        if ($name -eq 'whisper-server.exe' -or $name -like '*.dll') {
            # Stream-copy (PS 5.1's ZipArchiveEntry facade lacks ExtractToFile).
            $src = $entry.Open()
            try {
                $dst = [System.IO.File]::Create((Join-Path $whisperTarget $name))
                try { $src.CopyTo($dst) } finally { $dst.Dispose() }
            } finally { $src.Dispose() }
        }
    }
} finally { $archive.Dispose() }

if (-not (Test-Path $whisperExe)) {
    throw 'whisper-server.exe missing after extract - bundle staging failed'
}
$staged = @(Get-ChildItem -Path $whisperTarget -File | Sort-Object Name)
Write-Host ("      staged " + $staged.Count + " whisper files under whisper\: " + (($staged.Name) -join ', '))

# UT-E (2027-01-01, user-reported voice failure on VM 192.168.5.79): the pinned
# whisper.cpp binaries are MSVC-built and dynamically link the VC++ runtime
# (PE import tables: whisper-server.exe/whisper.dll/llama.dll/ggml.dll ->
# MSVCP140+VCRUNTIME140+VCRUNTIME140_1; ggml-base.dll additionally -> VCOMP140
# for OpenMP). The release ZIP does NOT carry them, and clean VMs have no VC++
# 2015-2022 redistributable -> whisper-server.exe died at load with 0xC0000135
# STATUS_DLL_NOT_FOUND (exit -1073741515). Stage the four imported runtime DLLs
# app-local next to the exe (redistributable; the application directory wins
# over System32 in the loader search order). Fail-closed: a build host missing
# any of them aborts instead of shipping a bundle that cannot start.
# concrt140.dll is NOT imported by anything in the closure - deliberately absent.
$vcruntimeDlls = @('msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'vcomp140.dll')
$system32 = Join-Path $env:WINDIR 'System32'
foreach ($rtDll in $vcruntimeDlls) {
    $rtSrc = Join-Path $system32 $rtDll
    if (-not (Test-Path $rtSrc)) {
        throw "VC++ runtime $rtDll not found in $system32 - cannot stage a self-contained whisper bundle (install the VC++ 2015-2022 redistributable on the build host)"
    }
    Copy-Item -Path $rtSrc -Destination (Join-Path $whisperTarget $rtDll) -Force
}
Write-Host ("      staged " + $vcruntimeDlls.Count + " VC++ runtime DLLs app-local (msvcp140/vcruntime140/vcruntime140_1/vcomp140 - fixes 0xC0000135 on machines without the redistributable)")

# --- 4. Harvest publish output -> Components.wxs ------------------------------
Write-Host '[4/7] Harvesting publish output into Components.wxs...'

function Get-Escaped {
    param([string]$Value)
    [System.Security.SecurityElement]::Escape($Value)
}

$files = @(Get-ChildItem -Path $publishDir -Recurse -File |
    Where-Object { $_.Extension -ne '.pdb' } |
    Sort-Object FullName)
if ($files.Count -eq 0) { throw "No files harvested from $publishDir" }

# Build a directory tree mirroring the publish output (excluding top level,
# which maps to APPLICATIONFOLDER). Ids are stable: derived from the
# lowercased relative path.
$root = @{ Name = 'CloudJump'; Id = 'APPLICATIONFOLDER'; Children = @{}; Files = @() }
foreach ($f in $files) {
    $rel   = $f.FullName.Substring($publishDir.Length).TrimStart('\')
    $parts = $rel -split '\\'
    $node  = $root
    for ($i = 0; $i -lt $parts.Count - 1; $i++) {
        $dirRel = ($parts[0..$i] -join '\').ToLowerInvariant()
        if (-not $node.Children.ContainsKey($parts[$i])) {
            $node.Children[$parts[$i]] = @{
                Name     = $parts[$i]
                Id       = 'DIR_' + (New-StableGuid $dirRel).Substring(0, 8)
                Children = @{}
                Files    = @()
            }
        }
        $node = $node.Children[$parts[$i]]
    }
    $node.Files += @{ Name = $parts[-1]; Source = $f.FullName; Rel = $rel }
}

$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine('<?xml version="1.0" encoding="UTF-8"?>')
[void]$sb.AppendLine('<!-- GENERATED by packaging/build-installer.ps1 - do not edit. -->')
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void]$sb.AppendLine('  <Fragment>')
[void]$sb.AppendLine('    <StandardDirectory Id="LocalAppDataFolder">')
[void]$sb.AppendLine('      <Directory Id="LocalProgramsFolder" Name="Programs">')
[void]$sb.AppendLine('        <Directory Id="APPLICATIONFOLDER" Name="CloudJump">')

function Add-DirXml {
    param($Node, [string]$Pad, [System.Text.StringBuilder]$Sb)
    foreach ($childName in (@($Node.Children.Keys) | Sort-Object)) {
        $child = $Node.Children[$childName]
        [void]$Sb.AppendLine("$Pad<Directory Id=""$($child.Id)"" Name=""$(Get-Escaped $child.Name)"">")
        Add-DirXml -Node $child -Pad "$Pad  " -Sb $Sb
        [void]$Sb.AppendLine("$Pad</Directory>")
    }
}
Add-DirXml -Node $root -Pad '          ' -Sb $sb

[void]$sb.AppendLine('        </Directory>')
[void]$sb.AppendLine('      </Directory>')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('    <ComponentGroup Id="AppFiles" Directory="APPLICATIONFOLDER">')
foreach ($f in $files) {
    $rel   = $f.FullName.Substring($publishDir.Length).TrimStart('\')
    $parts = $rel -split '\\'
    if ($parts.Count -gt 1) {
        $dirRel = ($parts[0..($parts.Count - 2)] -join '\').ToLowerInvariant()
        # find the id of the containing directory via the tree
        $node = $root
        foreach ($p in $parts[0..($parts.Count - 2)]) {
            $node = $node.Children[$p]
        }
        $dirId = $node.Id
    } else {
        $dirId = 'APPLICATIONFOLDER'
    }
    $stable = New-StableGuid $rel
    $cmpId  = 'cmp_' + $stable.Substring(0, 8).Replace('-', '')
    $filId  = 'fil_' + $stable.Substring(0, 8).Replace('-', '')
    [void]$sb.AppendLine("      <Component Id=""$cmpId"" Guid=""{$stable}"" Directory=""$dirId"">")
    [void]$sb.AppendLine("        <File Id=""$filId"" Name=""$(Get-Escaped $parts[-1])"" Source=""$(Get-Escaped $f.FullName)"" KeyPath=""yes"" />")
    [void]$sb.AppendLine('      </Component>')
}
[void]$sb.AppendLine('    </ComponentGroup>')
[void]$sb.AppendLine('  </Fragment>')
[void]$sb.AppendLine('</Wix>')
Set-Content -Path $componentsWxs -Value $sb.ToString() -Encoding UTF8

# --- 5. WiX build -------------------------------------------------------------
$msiName = "CloudJump-$version-x64.msi"
$msiPath = Join-Path $outDir $msiName
Write-Host "[5/7] Building $msiName ..."
Push-Location $packagingDir
try {
    & dotnet wix build Product.wxs out/Components.wxs -ext WixToolset.UI.wixext -d "ProductVersion=$version" -d "ProductCode=$productCode" -o "out/$msiName"
    if ($LASTEXITCODE -ne 0) { throw 'dotnet wix build failed' }
} finally { Pop-Location }

# --- 6. Verify per-version ProductCode + stable UpgradeCode landed in the MSI --
# The whole point of the RM-PACKAGING fix is that ProductCode changes with the
# version (enabling major upgrades) while UpgradeCode stays fixed. Do not trust
# the build log: decompile the MSI and confirm both values landed in the
# Property table (mirrors build-arm64-installer.ps1 step 7).
Write-Host '[6/7] Verifying MSI product identity (per-version ProductCode, stable UpgradeCode)...'
$expectedUpgradeCode = '{70C47237-74FA-4B96-B276-0A6B01DA1DBC}'
Push-Location $packagingDir
$decompWxi = Join-Path $outDir '.x64-identity-check.wxi'
try {
    & dotnet wix msi decompile "out/$msiName" -o $decompWxi
    if ($LASTEXITCODE -ne 0) { throw 'dotnet wix msi decompile failed' }
    $decompText = Get-Content -Path $decompWxi -Raw
    if ($decompText -notmatch [regex]::Escape($expectedUpgradeCode)) {
        throw "x64 MSI does not carry the expected UpgradeCode $expectedUpgradeCode"
    }
    if ($decompText -notmatch [regex]::Escape($productCode)) {
        throw "x64 MSI does not carry the per-version ProductCode $productCode"
    }
} finally { Pop-Location }
Remove-Item $decompWxi -Force -ErrorAction SilentlyContinue

# --- 7. SHA-256 checksums -------------------------------------------------------
Write-Host '[7/7] Writing SHA-256 checksums...'
$hash    = (Get-FileHash -Path $msiPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = "$msiPath.sha256"
Set-Content -Path $shaPath -Value "$hash  $msiName" -Encoding ascii

Write-Host ''
Write-Host "MSI:     $msiPath"
Write-Host "SHA256:  $shaPath"
Write-Host "$hash  $msiName"