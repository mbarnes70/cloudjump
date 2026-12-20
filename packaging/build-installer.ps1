#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the CloudJump per-user MSI (WiX v5) and its SHA-256 checksums file.

.DESCRIPTION
    Full pipeline (DESIGN.md section 6.11):
      1. dotnet tool restore        (WiX v5 CLI from packaging/dotnet-tools.json)
      2. read <Version> from src/CloudJump.App/CloudJump.App.csproj  (single source of truth)
      3. dotnet publish CloudJump.App (win-x64, self-contained) -> packaging/out/publish
      4. harvest publish output    -> packaging/out/Components.wxs
         (one component per file; stable GUIDs derived from relative paths so
          rebuilds keep stable component identities for upgrade/repair)
      5. dotnet wix build          -> packaging/out/CloudJump-<ver>-x64.msi
      6. SHA-256 checksums         -> packaging/out/CloudJump-<ver>-x64.msi.sha256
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
Write-Host '[1/6] Restoring WiX toolset (packaging/dotnet-tools.json)...'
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
Write-Host '[2/6] Reading product version...'
[xml]$csprojXml = Get-Content -Path $appCsproj -Raw
$versionNode = $csprojXml.SelectSingleNode('//Version')
if ($null -eq $versionNode) { throw "No <Version> element found in $appCsproj" }
$version = $versionNode.InnerText.Trim()
if (-not $version) { throw '<Version> in the app csproj is empty' }
Write-Host "      version = $version"

# --- 3. Publish ---------------------------------------------------------------
if (-not $SkipPublish) {
    Write-Host "[3/6] Publishing CloudJump.App ($Configuration, win-x64, self-contained)..."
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
    Write-Host '[3/6] Skipping publish (-SkipPublish).'
    if (-not (Test-Path $publishDir)) { throw "publish output not found: $publishDir (run without -SkipPublish)" }
}

# --- 4. Harvest publish output -> Components.wxs ------------------------------
Write-Host '[4/6] Harvesting publish output into Components.wxs...'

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
Write-Host "[5/6] Building $msiName ..."
Push-Location $packagingDir
try {
    & dotnet wix build Product.wxs out/Components.wxs -ext WixToolset.UI.wixext -d "ProductVersion=$version" -o "out/$msiName"
    if ($LASTEXITCODE -ne 0) { throw 'dotnet wix build failed' }
} finally { Pop-Location }

# --- 6. SHA-256 checksums -------------------------------------------------------
Write-Host '[6/6] Writing SHA-256 checksums...'
$hash    = (Get-FileHash -Path $msiPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = "$msiPath.sha256"
Set-Content -Path $shaPath -Value "$hash  $msiName" -Encoding ascii

Write-Host ''
Write-Host "MSI:     $msiPath"
Write-Host "SHA256:  $shaPath"
Write-Host "$hash  $msiName"