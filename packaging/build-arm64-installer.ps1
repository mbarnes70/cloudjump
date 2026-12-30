#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the CloudJump per-user ARM64 MSI (WiX v5) and its SHA-256 checksums
    file. Phase-5 ARM64 build path (task P5-ARM64); sibling of
    build-installer.ps1 (the x64 pipeline), which this script does not touch.

.DESCRIPTION
    Pipeline:
      1. dotnet tool restore        (WiX v5 CLI from packaging/dotnet-tools.json)
      2. read <Version> from src/CloudJump.App/CloudJump.App.csproj
         (single source of truth - same as the x64 pipeline; nothing hardcoded)
      2b. compute the per-version ProductCode:
          SHA256("cloudjump-arm64-productcode-<Version>") -> GUID, passed to
          WiX as -d "ProductCode=..." so the ProductCode DETERMINISTIC-ALLY
          changes with each version (enables in-place major upgrades; see the
          Product identity section below).
      3. dotnet publish CloudJump.App (win-arm64, self-contained)
         -> packaging/out/publish-arm64
      4. harvest publish output    -> packaging/out/Components.arm64.wxs
         (one component per file; stable GUIDs derived from relative paths so
          rebuilds keep stable component identities for upgrade/repair)
      5. dotnet wix build Product.arm64.wxs
         -> packaging/out/CloudJump-<ver>-arm64.msi
      6. SHA-256 checksums         -> packaging/out/CloudJump-<ver>-arm64.msi.sha256
         (sha256sum-compatible: "<hash>  <filename>")
      7. verify the MSI's product identity (decompile + check the per-version
         ProductCode and the distinct UpgradeCode; fail the build if wrong)

    Product identity (also documented in the header of Product.arm64.wxs):
      * UpgradeCode {BEE150EC-A380-B8CC-DF74-D20AEAC14B7D}
          = GUID form of the first 16 bytes of
            SHA256("cloudjump-arm64-upgradecode") - deterministic, with the
            architecture baked into the seed. Distinct from the x64
            UpgradeCode {70C47237-74FA-4B96-B276-0A6B01DA1DBC}
            (packaging/Product.wxs), so MajorUpgrade can never treat an
            installed x64 CloudJump as a predecessor of the arm64 product
            (or vice versa).
      * ProductCode = SHA256("cloudjump-arm64-productcode-<Version>") -> GUID,
          a DETERMINISTIC per-version value computed in step 2b and passed to
          WiX via -d "ProductCode=...". The .wxs references $(var.ProductCode)
          so the computed value lands in the MSI Property table. This makes the
          ProductCode change with each release, which is REQUIRED for in-place
          major upgrades (RM-PACKAGING): a stable UpgradeCode + a higher
          ProductVersion must yield a DIFFERENT ProductCode, otherwise the MSI
          engine rejects the upgrade with error 1638. The old fixed pin
          {7A385FDE-853F-1C64-F321-34A38CE4191F} (pinned regardless of
          version) is retired. Step 7 re-verifies the per-version ProductCode
          and the distinct UpgradeCode on every build.

    No admin rights are required for any step (same as the x64 pipeline):
    WiX runs as a user-level dotnet local tool, the NuGet cache is user-level,
    and the MSI installs per-user (see Product.arm64.wxs).

.PARAMETER Configuration
    Debug or Release (default: Release).

.PARAMETER SkipPublish
    Reuse the existing packaging/out/publish-arm64 output (skip step 3).

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File packaging\build-arm64-installer.ps1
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
$publishDir    = Join-Path $outDir 'publish-arm64'
$componentsWxs = Join-Path $outDir 'Components.arm64.wxs'
# Stable product identity: UpgradeCode is fixed for the arm64 line; the
# ProductCode is DETERMINISTIC PER VERSION (computed in step 2b below, so it
# changes with each release - see RM-PACKAGING). Both are verified in step 7.
$expectedUpgradeCode = '{BEE150EC-A380-B8CC-DF74-D20AEAC14B7D}'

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
# SHA256("cloudjump-arm64-productcode-<version>") in GUID form.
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
$productCode = New-StableGuid "cloudjump-arm64-productcode-$version"
Write-Host "      productCode = $productCode"

# --- 3. Publish (win-arm64) ---------------------------------------------------
if (-not $SkipPublish) {
    Write-Host "[3/7] Publishing CloudJump.App ($Configuration, win-arm64, self-contained)..."
    if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
    & dotnet publish $appCsproj -c $Configuration -r win-arm64 --self-contained true -o $publishDir -p:PlatformTarget=AnyCPU
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

    # dotnet publish does NOT copy the WinUI compiled-XAML artifacts into the
    # -o output: the .xbf files (App.xaml / MainWindow.xaml compiled to
    # binary) and the app's resource index (.pri). A normal build produces
    # them in the build output dir, but publish leaves them behind. Without
    # them the app crashes on launch with XamlParseException. Copy them from
    # the win-arm64 build output so the harvested MSI ships a working app
    # (same reasoning as step 3 of build-installer.ps1).
    $appName     = [System.IO.Path]::GetFileNameWithoutExtension($appCsproj)
    $appPriName  = "$appName.pri"
    $msbArgs = @($appCsproj, '-nologo', '-getProperty:TargetDir',
                     "-p:Configuration=$Configuration", '-p:RuntimeIdentifier=win-arm64',
                     '-p:SelfContained=true', '-p:PlatformTarget=AnyCPU')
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

# --- 4. Harvest publish output -> Components.arm64.wxs ------------------------------
Write-Host '[4/7] Harvesting publish output into Components.arm64.wxs...'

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
        $dirRel = (($parts[0..$i]) -join '\').ToLowerInvariant()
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
[void]$sb.AppendLine('<!-- GENERATED by packaging/build-arm64-installer.ps1 - do not edit. -->')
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
        $dirRel = (($parts[0..($parts.Count - 2)]) -join '\').ToLowerInvariant()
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
$msiName = "CloudJump-$version-arm64.msi"
$msiPath = Join-Path $outDir $msiName
Write-Host "[5/7] Building $msiName ..."
Push-Location $packagingDir
try {
    & dotnet wix build Product.arm64.wxs out/Components.arm64.wxs -ext WixToolset.UI.wixext -d "ProductVersion=$version" -d "ProductCode=$productCode" -o "out/$msiName"
    if ($LASTEXITCODE -ne 0) { throw 'dotnet wix build failed' }
} finally { Pop-Location }

# --- 6. SHA-256 checksums -------------------------------------------------------
Write-Host '[6/7] Writing SHA-256 checksums...'
$hash    = (Get-FileHash -Path $msiPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = "$msiPath.sha256"
Set-Content -Path $shaPath -Value "$hash  $msiName" -Encoding ascii

# --- 7. Verify product identity (per-version ProductCode, distinct UpgradeCode) ----
Write-Host '[7/7] Verifying MSI product identity (per-version ProductCode, stable UpgradeCode)...'
Push-Location $packagingDir
$decompWxi = Join-Path $outDir '.arm64-identity-check.wxi'
try {
    & dotnet wix msi decompile "out/$msiName" -o $decompWxi
    if ($LASTEXITCODE -ne 0) { throw 'dotnet wix msi decompile failed' }
    $decompText = Get-Content -Path $decompWxi -Raw
    if ($decompText -notmatch [regex]::Escape($expectedUpgradeCode)) {
        throw "arm64 MSI does not carry the expected UpgradeCode $expectedUpgradeCode"
    }
    if ($decompText -notmatch [regex]::Escape($productCode)) {
        throw "arm64 MSI does not carry the per-version ProductCode $productCode"
    }
} finally { Pop-Location }
Remove-Item $decompWxi -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host "MSI:     $msiPath"
Write-Host "SHA256:  $shaPath"
Write-Host "$hash  $msiName"
