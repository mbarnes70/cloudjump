<#
README
======
smoke-check.ps1 - App boot + memory smoke-check (regression guard for the P0
memory explosion fixed in a462286). Launches CloudJump.App, waits for
"OnLaunched: complete" in %LOCALAPPDATA%\CloudJump\boot.log, samples working
set every 10 s, and FAILs on UNHANDLED exceptions or >GrowthMb growth.

Usage (from repo root, PowerShell 5.1+):
    powershell -ExecutionPolicy Bypass -File tools\CloudJump.SmokeCheck\smoke-check.ps1
    powershell -ExecutionPolicy Bypass -File tools\CloudJump.SmokeCheck\smoke-check.ps1 -Build
Options:
    -Build              run 'dotnet build src/CloudJump.App -c Release' first
    -DurationSeconds N  memory sampling window (default 60)
    -GrowthMb N         allowed growth first->last sample, MB (default 200)
    -ExePath PATH       override app exe path (for failure-path testing)
Exit code 0 = PASS, non-zero = FAIL.
#>
[CmdletBinding()]
param(
    [switch]$Build,
    [int]$DurationSeconds = 60,
    [int]$GrowthMb = 200,
    [int]$BootTimeoutSeconds = 60,
    [string]$ExePath = '',
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'
# PS 5.1: $PSScriptRoot is not available in param defaults, resolve here.
if (-not $PSScriptRoot) { throw 'PSScriptRoot unavailable - run this as a .ps1 script file' }
if (-not $RepoRoot) { $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path }
if (-not $ExePath) { $ExePath = Join-Path $RepoRoot 'src\CloudJump.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\CloudJump.App.exe' }
$fail = @()
# NOTE: PowerShell variables are case-insensitive, so do NOT reuse $exeResolved
# alongside $ExePath (they are the same variable).
$exeResolved = (Resolve-Path -LiteralPath $ExePath -ErrorAction SilentlyContinue)
if ($exeResolved) { $exeResolved = $exeResolved.Path } else { $exeResolved = $ExePath }
$exeName = [IO.Path]::GetFileNameWithoutExtension($exeResolved)
$bootLog = Join-Path $env:LOCALAPPDATA 'CloudJump\boot.log'

function Write-Section($t) { Write-Host ""; Write-Host "== $t ==" -ForegroundColor Cyan }

# --- 0. Preconditions -------------------------------------------------------
Write-Section "Preconditions"
if (-not (Test-Path -LiteralPath $exeResolved)) {
    Write-Host "FAIL: exe not found: $exeResolved" -ForegroundColor Red
    Write-Host "      Build it first: dotnet build src/CloudJump.App -c Release  (or rerun with -Build)"
    exit 2
}
Write-Host "exe: $exeResolved"

$existing = Get-Process -Name $exeName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "FAIL: app already running (PID(s) $($existing.Id -join ', ')). Close it and retry." -ForegroundColor Red
    exit 2
}
Write-Host "no existing process OK"

# --- 1. Optional build ------------------------------------------------------
if ($Build) {
    Write-Section "Build (-Build)"
    dotnet build (Join-Path $RepoRoot 'src\CloudJump.App') -c Release
    if ($LASTEXITCODE -ne 0) { Write-Host "FAIL: dotnet build exited $LASTEXITCODE" -ForegroundColor Red; exit 2 }
}

# --- 2. Rotate boot.log, launch, wait for OnLaunched: complete ---------------
Write-Section "Boot check"
if (Test-Path -LiteralPath $bootLog) {
    $rotated = "$bootLog.prev"
    Move-Item -LiteralPath $bootLog -Destination $rotated -Force
    Write-Host "rotated old boot.log -> boot.log.prev"
}
$logDir = Split-Path $bootLog
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir | Out-Null }

$p = Start-Process -FilePath $exeResolved -WorkingDirectory (Split-Path $exeResolved) -PassThru
Write-Host "launched PID $($p.Id)"

$booted = $false; $unhandled = $false
$deadline = (Get-Date).AddSeconds($BootTimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    if ($p.HasExited) { break }
    if (Test-Path -LiteralPath $bootLog) {
        $content = Get-Content -LiteralPath $bootLog -Raw -ErrorAction SilentlyContinue
        if ($content -match 'UNHANDLED') { $unhandled = $true; break }
        if ($content -match 'OnLaunched: complete') { $booted = $true; break }
    }
}

if (-not (Test-Path -LiteralPath $bootLog)) {
    $fail += "no boot.log at $bootLog (app may never have written it)"
}
if ($unhandled) { $fail += "UNHANDLED exception in boot.log" }
if (-not $booted) { $fail += "'OnLaunched: complete' never appeared within ${BootTimeoutSeconds}s" }

$tail = if (Test-Path -LiteralPath $bootLog) { (Get-Content -LiteralPath $bootLog -Tail 15) -join "`n" } else { "(boot.log missing)" }
Write-Host "--- boot.log tail ---"
Write-Host $tail
Write-Host "---------------------"

if (-not $booted -or $unhandled) {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    $fail | ForEach-Object { Write-Host "FAIL: $_" -ForegroundColor Red }
    Write-Host "RESULT: FAIL (boot)" -ForegroundColor Red
    exit 1
}
Write-Host "boot OK ('OnLaunched: complete' seen, no UNHANDLED)" -ForegroundColor Green

# --- 3. Memory sampling -----------------------------------------------------
Write-Section "Memory samples (working set, every 10 s for ${DurationSeconds}s)"
$samples = @()
$sampleEnd = (Get-Date).AddSeconds($DurationSeconds)
while ($true) {
    $proc = Get-Process -Id $p.Id -ErrorAction SilentlyContinue
    if (-not $proc -or $proc.HasExited) { $fail += "app process exited during sampling"; break }
    $mb = [math]::Round($proc.WorkingSet64 / 1MB, 1)
    $samples += $mb
    $elapsed = [math]::Round(((Get-Date) - $p.StartTime).TotalSeconds, 1)
    Write-Host ("{0,8} s  {1,8} MB" -f $elapsed, $mb)
    if ((Get-Date) -ge $sampleEnd) { break }
    Start-Sleep -Seconds 10
}

# --- 4. Kill + verdict ------------------------------------------------------
Write-Section "Teardown"
if (-not $p.HasExited) {
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    Write-Host "killed PID $($p.Id)"
}

if ($samples.Count -ge 2) {
    $growth = [math]::Round($samples[-1] - $samples[0], 1)
    Write-Host ("growth first->last: {0} MB (limit {1} MB)" -f $growth, $GrowthMb)
    if ($growth -gt $GrowthMb) { $fail += "working set grew ${growth} MB > ${GrowthMb} MB limit" }
} elseif ($samples.Count -eq 1) {
    Write-Host ("single sample: {0} MB (no growth measurable)" -f $samples[0])
}

Write-Section "Summary"
if ($fail.Count -gt 0) {
    $fail | ForEach-Object { Write-Host "FAIL: $_" -ForegroundColor Red }
    Write-Host "RESULT: FAIL" -ForegroundColor Red
    exit 1
}
Write-Host ("samples: {0}" -f ($samples -join ', '))
Write-Host "RESULT: PASS" -ForegroundColor Green
exit 0
