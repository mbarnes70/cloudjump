#Requires -Modules CredentialManager
<#
.SYNOPSIS
    Upgrade-path smoke test: installs v0.1.0 on the trial VM, then runs the
    v0.2.0 MSI over it the same way a user would (plain `msiexec /i`) and
    verifies the MSI upgrade machinery actually replaced the old product.

    This exists because the 2026-12-29 manual test reported "it did not do an
    upgrade; I had to manually uninstall the old version". The packaging source
    declares MajorUpgrade with a stable UpgradeCode across v0.1.0..v0.2.0, so
    an in-place upgrade SHOULD work. This script proves or disproves that on a
    real machine instead of arguing from source.

    Steps:
      1. Connect (WinRM, credentials from Credential Manager TERMSRV/<ip>).
      2. Clean slate: uninstall any CloudJump present, wait for it to go.
      3. Install the OLD MSI (default 0.1.0 x64 signed); verify registry.
      4. Install the NEW MSI (default 0.2.0 x64 signed) over it; verify:
         - msiexec exit 0
         - uninstall registry shows exactly ONE CloudJump entry at 0.2.0
         - the 0.1.0 ProductCode GUID is GONE (product actually replaced)
         - install folder + exe still present
      5. Uninstall 0.2.0 and verify the VM is clean again.

    Exit code 0 = PASS, 1 = FAIL. Safe to re-run (always starts from clean).
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$OldMsi,

    [Parameter(Mandatory = $true)]
    [string]$NewMsi,

    [Parameter()]
    [string]$Vm = "192.168.5.79",

    [Parameter()]
    [string]$WorkDir = "C:\Temp\CloudJumpUpgradeSmoke"
)

$ErrorActionPreference = "Stop"
$failures = 0

function Step { param([string]$Msg) Write-Host "`n=== $Msg ===" -ForegroundColor Cyan }
function Pass { param([string]$Msg) Write-Host "PASS: $Msg" -ForegroundColor Green }
function Fail { param([string]$Msg) Write-Host "FAIL: $Msg" -ForegroundColor Red; $script:failures++ }

# --- credentials -----------------------------------------------------------
function Get-CredentialFromStore {
    param([string]$Target)
    try {
        $cred = Get-StoredCredential -Target $Target -ErrorAction Stop
        if ($null -ne $cred) {
            Pass "Loaded credentials from Credential Manager for $Target"
            return $cred
        }
    } catch { }
    Write-Host "WARN: no stored credential for $Target; prompting"
    return Get-Credential -Message "Enter credentials for $Vm"
}

Step "Preflight"
foreach ($f in @($OldMsi, $NewMsi)) {
    if (-not (Test-Path $f)) { Fail "Missing MSI: $f"; exit 1 }
    Pass "Found $f"
}
if (-not (Test-NetConnection -ComputerName $Vm -Port 5985 -InformationLevel Quiet -WarningAction SilentlyContinue)) {
    Fail "VM $Vm unreachable on WinRM 5985 - aborting (cannot run upgrade test)"
    exit 1
}
Pass "VM $Vm reachable on WinRM 5985"

$targetName = "TERMSRV/$Vm"
$credential = Get-CredentialFromStore -Target $targetName
$sessionOption = New-PSSessionOption -SkipCACheck -SkipCNCheck
$session = New-PSSession -ComputerName $Vm -Credential $credential -SessionOption $sessionOption
Pass "Session created"

try {
    Step "Clean slate on VM"
    Invoke-Command -Session $session -ScriptBlock {
        param($WorkDir)
        New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
        # Remove any CloudJump already present (both registries, both hives).
        $keys = Get-ItemProperty `
            -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
                   "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" `
            -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like "CloudJump*" }
        foreach ($k in $keys) {
            $guid = Split-Path $k.PSPath -Leaf
            Write-Host "Removing pre-existing: $($k.DisplayName) $guid"
            $p = Start-Process msiexec.exe -ArgumentList "/x", "{$($guid.Trim('{}'))}", "/qn", "/norestart" -Wait -PassThru
            Write-Host "  msiexec /x exit: $($p.ExitCode)"
            if ($p.ExitCode -eq 1605) {
                # Orphan registry key (product binary absent): msiexec cannot remove
                # it, so delete the key directly or it pollutes later registry checks.
                Remove-Item -Path $k.PSPath -Force -ErrorAction SilentlyContinue
                Write-Host "  removed orphan key $guid (1605)"
            }
        }
    } -ArgumentList $WorkDir
    Start-Sleep -Seconds 5
    Pass "Clean slate done"

    Step "Stage MSIs on VM"
    Copy-Item -Path $OldMsi -Destination "$WorkDir\Old.msi" -ToSession $session -Force
    Copy-Item -Path $NewMsi -Destination "$WorkDir\New.msi" -ToSession $session -Force
    Pass "Staged Old.msi + New.msi"

    Step "Install OLD MSI (expect success)"
    $oldInstall = Invoke-Command -Session $session -ScriptBlock {
        param($WorkDir)
        $p = Start-Process msiexec.exe -ArgumentList "/i", "$WorkDir\Old.msi", "/qn", "/norestart" -Wait -PassThru
        $entries = Get-ItemProperty `
            -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
                   "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" `
            -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like "CloudJump*" }
        [PSCustomObject]@{
            ExitCode    = $p.ExitCode
            Entries     = @($entries | ForEach-Object { [PSCustomObject]@{ Name = $_.DisplayName; Version = $_.DisplayVersion; Guid = (Split-Path $_.PSPath -Leaf) } })
            InstallDir  = ($entries | Select-Object -First 1).InstallLocation
        }
    } -ArgumentList $WorkDir

    if ($oldInstall.ExitCode -ne 0) { Fail "OLD install exit $($oldInstall.ExitCode)" } else { Pass "OLD install exit 0" }
    if ($oldInstall.Entries.Count -eq 1 -and $oldInstall.Entries[0].Version -like "0.1.*") {
        Pass "OLD registered: $($oldInstall.Entries[0].Name) $($oldInstall.Entries[0].Guid) version $($oldInstall.Entries[0].Version)"
        $oldGuid = $oldInstall.Entries[0].Guid
    } else {
        Fail "OLD registry state unexpected: $($oldInstall.Entries.Count) entry(ies): $($oldInstall.Entries | ConvertTo-Json -Compress)"
        $oldGuid = $null
    }

    Step "UPGRADE: install NEW MSI over OLD (the behavior under test)"
    $newInstall = Invoke-Command -Session $session -ScriptBlock {
        param($WorkDir)
        $p = Start-Process msiexec.exe -ArgumentList "/i", "$WorkDir\New.msi", "/qn", "/norestart" -Wait -PassThru
        $entries = Get-ItemProperty `
            -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
                   "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" `
            -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like "CloudJump*" }
        [PSCustomObject]@{
            ExitCode   = $p.ExitCode
            Entries    = @($entries | ForEach-Object { [PSCustomObject]@{ Name = $_.DisplayName; Version = $_.DisplayVersion; Guid = (Split-Path $_.PSPath -Leaf) } })
            InstallDir = ($entries | Select-Object -First 1).InstallLocation
        }
    } -ArgumentList $WorkDir

    if ($newInstall.ExitCode -ne 0) { Fail "NEW install exit $($newInstall.ExitCode)" } else { Pass "NEW install exit 0" }

    if ($newInstall.Entries.Count -eq 1) {
        Pass "Exactly ONE CloudJump entry after upgrade (old product was replaced)"
    } else {
        Fail "Expected 1 CloudJump entry, found $($newInstall.Entries.Count): $($newInstall.Entries | ConvertTo-Json -Compress)"
    }

    if ($newInstall.Entries.Count -ge 1 -and $newInstall.Entries[0].Version -like "0.2.*") {
        Pass "Upgraded version is 0.2.x: $($newInstall.Entries[0].Version)"
    } else {
        Fail "Version after upgrade is not 0.2.x: $($newInstall.Entries.Version -join ',')"
    }

    if ($oldGuid) {
        $stillThere = $newInstall.Entries | Where-Object { $_.Guid -eq $oldGuid }
        if ($stillThere) { Fail "OLD ProductCode $oldGuid STILL registered - upgrade did NOT replace the old product" }
        else { Pass "OLD ProductCode $oldGuid gone (product genuinely replaced)" }
    }

    # Install folder + exe sanity.
    # NOTE: this product's MSI does not author the InstallLocation registry value
    # (WiX does not write it by default; the old 0.1.0 entries lacked it too), so the
    # canonical per-user install dir is the source of truth here - same path
    # trial-smoke.ps1 uses. InstallLocation, if present, is preferred as a fallback.
    $folderCheck = Invoke-Command -Session $session -ScriptBlock {
        param($InstallDir)
        $dir = $InstallDir
        if (-not $dir) { $dir = Join-Path $env:LOCALAPPDATA "Programs\CloudJump" }
        $exe = Join-Path $dir "CloudJump.App.exe"
        [PSCustomObject]@{ Dir = $dir; DirExists = (Test-Path $dir); ExeExists = (Test-Path $exe) }
    } -ArgumentList $newInstall.InstallDir
    if ($folderCheck.DirExists -and $folderCheck.ExeExists) { Pass "Install folder + exe present: $($folderCheck.Dir)" }
    else { Fail "Install folder/exe missing: $($folderCheck | ConvertTo-Json -Compress)" }

    Step "Cleanup: uninstall 0.2.0"
    $cleanup = Invoke-Command -Session $session -ScriptBlock {
        param($WorkDir)
        $entries = Get-ItemProperty `
            -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
                   "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" `
            -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like "CloudJump*" }
        foreach ($k in $entries) {
            $guid = Split-Path $k.PSPath -Leaf
            $p = Start-Process msiexec.exe -ArgumentList "/x", $guid, "/qn", "/norestart" -Wait -PassThru
            Write-Host "  Uninstalled $guid exit $($p.ExitCode)"
            if ($p.ExitCode -eq 1605) {
                # Orphan registry key (product binary absent): remove it directly.
                Remove-Item -Path $k.PSPath -Force -ErrorAction SilentlyContinue
                Write-Host "  removed orphan key $guid (1605)"
            }
        }
        Start-Sleep -Seconds 3
        $left = Get-ItemProperty `
            -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
                   "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" `
            -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like "CloudJump*" }
        [PSCustomObject]@{ Left = @($left).Count }
    } -ArgumentList $WorkDir
    if ($cleanup.Left -eq 0) { Pass "VM cleaned: no CloudJump entries remain" }
    else { Fail "$($cleanup.Left) CloudJump entr(ies) remain after cleanup" }
}
finally {
    Remove-PSSession $session -ErrorAction SilentlyContinue
}

Write-Host ""
if ($failures -eq 0) {
    Write-Host "UPGRADE SMOKE: PASS (0 failures)" -ForegroundColor Green
    exit 0
} else {
    Write-Host "UPGRADE SMOKE: FAIL ($failures failure(s))" -ForegroundColor Red
    exit 1
}