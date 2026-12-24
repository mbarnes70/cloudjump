# trial-smoke.ps1 - VM smoke test for CloudJump installer
# Parameters: -MsiPath <path>, -Vm <ip>, -WorkDir <staging dir>, -ExpectedSha256 <optional hex>
# Credentials read from Windows Credential Manager (TERMSRV/<ip>) or prompted at runtime.

param(
    [Parameter(Mandatory=$true)]
    [string]$MsiPath,

    [Parameter()]
    [string]$Vm = "192.168.5.79",

    [Parameter()]
    [string]$WorkDir = "C:\Temp\CloudJumpTrial",

    [Parameter()]
    [string]$ExpectedSha256 = ""
)

$ErrorActionPreference = 'Stop'

# Get credentials from Credential Manager or prompt
function Get-CredentialFromStore {
    param([string]$Target)
    try {
        $cred = Get-StoredCredential -Target $Target -ErrorAction Stop
        Write-Host "PASS: Loaded credentials from Credential Manager for $Target"
        return $cred
    }
    catch {
        Write-Host "INFO: No stored credential for $Target, prompting..."
        return Get-Credential -Message "Enter credentials for $Vm"
    }
}

# Build WinRM session with skip cert checks (matches existing vm scripts)
$sessionOption = New-PSSessionOption -SkipCACheck -SkipCNCheck
$script:smokeFailed = $false

# Get credentials
$targetName = "TERMSRV/$Vm"
$credential = Get-CredentialFromStore -Target $targetName

# Create session
Write-Host "[1/9] Creating WinRM session to $Vm..."
$session = New-PSSession -ComputerName $Vm -Credential $credential -SessionOption $sessionOption
if (-not $session) { Write-Error "FAIL: Could not create session"; exit 1 }
Write-Host "PASS: Session created"

try {
    # Step 2: Stage MSI to VM (MUST happen locally - the script block below runs
    # ON the VM and cannot see local paths; -ToSession copies over WinRM).
    Write-Host "[2/9] Copying MSI to VM staging directory..."
    Invoke-Command -Session $session -ScriptBlock {
        param($WorkDir)
        New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
    } -ArgumentList $WorkDir
    Copy-Item -Path $MsiPath -Destination "$WorkDir\CloudJump.msi" -ToSession $session -Force
    Write-Host "PASS: MSI copied to $WorkDir"

    Invoke-Command -Session $session -ScriptBlock {
        param($MsiPath, $WorkDir, $ExpectedSha256)
        $ErrorActionPreference = 'Stop'

        # Step 2b: verify staged MSI arrived
        if (-not (Test-Path "$WorkDir\CloudJump.msi")) {
            Write-Error "FAIL: staged MSI not found at $WorkDir\CloudJump.msi"
        }
        Write-Host "PASS: staged MSI verified"

        # Step 2c: optional pre-install SHA-256 check (fail-closed). When
        # -ExpectedSha256 is supplied, verify the staged file's hash BEFORE
        # any msiexec invocation; a mismatch aborts the smoke test so the
        # MSI is never installed. When omitted, this block is skipped and
        # behavior is unchanged.
        if ($ExpectedSha256) {
            $stagedHash = (Get-FileHash -Path "$WorkDir\CloudJump.msi" -Algorithm SHA256).Hash
            if ($stagedHash -ine $ExpectedSha256.Trim()) {
                Write-Error "FAIL: staged MSI SHA-256 mismatch - expected $ExpectedSha256, got $stagedHash; aborting before install (msiexec not run)"
            }
            Write-Host "PASS: staged MSI SHA-256 matches expected value"
        }

        # Step 3: Silent install
        Write-Host "[3/9] Running silent MSI install..."
        $installResult = Start-Process -FilePath "msiexec.exe" -ArgumentList "/i", "$WorkDir\CloudJump.msi", "/qn", "/norestart" -Wait -PassThru
        if ($installResult.ExitCode -ne 0) {
            Write-Error "FAIL: MSI install returned exit code $($installResult.ExitCode)"
        }
        Write-Host "PASS: MSI installed silently"

        # Step 4: Verify install (check exe exists)
        Write-Host "[4/9] Verifying installation..."
        $exePath = "$env:LOCALAPPDATA\Programs\CloudJump\CloudJump.App.exe"
        if (-not (Test-Path $exePath)) {
            Write-Error "FAIL: Executable not found at $exePath"
        }
        Write-Host "PASS: Executable verified at $exePath"

        # Step 5: Launch app and verify boot completed
        # NOTE: WinRM lands in session 0, which has NO interactive desktop -
        # WinUI 3 XAML init fails there (0xc000027b / ACCESS_DENIED in
        # Microsoft.UI.Xaml.dll). Launch via a scheduled task with LogonType
        # Interactive so the app runs in the logged-on user's session instead.
        Write-Host "[5/9] Launching CloudJump (interactive-session scheduled task)..."
        $taskName = "CloudJumpTrialSmoke"
        $exePath = "$env:LOCALAPPDATA\Programs\CloudJump\CloudJump.App.exe"
        $bootLog = "$env:LOCALAPPDATA\CloudJump\boot.log"
        $bootLinesBefore = 0
        if (Test-Path $bootLog) { $bootLinesBefore = @(Get-Content $bootLog).Count }
        try {
            $action = New-ScheduledTaskAction -Execute $exePath
            $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited
            Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Force | Out-Null
            Start-ScheduledTask -TaskName $taskName
        }
        catch {
            Write-Error "FAIL: could not start CloudJump via scheduled task - $($_.Exception.Message)"
        }

        # Wait for the process to appear (app boot takes ~6s once it starts)
        $process = $null
        for ($i = 0; $i -lt 15; $i++) {
            Start-Sleep -Seconds 2
            $process = Get-Process CloudJump.App -ErrorAction SilentlyContinue
            if ($process) { break }
        }
        if (-not $process) {
            Write-Error "FAIL: CloudJump.App process not found after scheduled-task launch"
        }
        Write-Host "PASS: Process started (PID $($process.Id), session $($process.SessionId))"
        if ($process.SessionId -eq 0) {
            Write-Error "FAIL: app launched in session 0 (no interactive desktop)"
        }

        # Verify full boot via the app's own boot.log: new lines must contain
        # "OnLaunched: complete". (Cross-session window enumeration is not
        # possible from WinRM session 0, so boot.log is the strongest signal.)
        $bootOk = $false
        for ($i = 0; $i -lt 15; $i++) {
            Start-Sleep -Seconds 2
            if (Test-Path $bootLog) {
                $newLines = @(Get-Content $bootLog) | Select-Object -Skip $bootLinesBefore
                if ($newLines -match 'OnLaunched: complete') { $bootOk = $true; break }
                if ($newLines -match 'UNHANDLED') {
                    Write-Error "FAIL: app logged an unhandled exception during boot: $($newLines | Select-String 'UNHANDLED' | Select-Object -First 1)"
                }
            }
        }
        if ($bootOk) {
            Write-Host "PASS: boot.log shows 'OnLaunched: complete' (full startup in interactive session)"
        }
        else {
            Write-Error "FAIL: boot.log did not show 'OnLaunched: complete' within 30s"
        }

        # Step 6: Kill app + clean up the launch task
        Write-Host "[6/9] Stopping CloudJump..."
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        if (Get-Process -Id $process.Id -ErrorAction SilentlyContinue) {
            Write-Error "FAIL: Process still running after Stop-Process"
        }
        Write-Host "PASS: Process terminated"
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue

        # Step 7: Uninstall
        Write-Host "[7/9] Running silent uninstall..."
        # The MSI is per-user (packaging/Product.wxs: Scope="perUser", installs to
        # %LOCALAPPDATA%\Programs\CloudJump), so its uninstall string lives under
        # HKCU. Check HKCU first; keep HKLM (+ WOW6432Node) as a fallback.
        # NOTE: repeated installs (e.g. prior ProductCode) can leave MULTIPLE
        # entries - collect them all and uninstall each one.
        $uninstallStrings = @(Get-ItemProperty -Path "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" |
                          Where-Object {$_.DisplayName -like "CloudJump*"}).UninstallString
        if ($uninstallStrings.Count -eq 0) {
            Write-Host "INFO: No uninstall string in HKCU, trying HKLM..."
            $uninstallStrings = @(Get-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" |
                              Where-Object {$_.DisplayName -like "CloudJump*"}).UninstallString
        }
        if ($uninstallStrings.Count -eq 0) {
            Write-Host "INFO: No uninstall string in HKLM, trying 32-bit..."
            $uninstallStrings = @(Get-ItemProperty -Path "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*" |
                              Where-Object {$_.DisplayName -like "CloudJump*"}).UninstallString
        }
        if ($uninstallStrings.Count -gt 0) {
            foreach ($uninstallString in $uninstallStrings) {
                Write-Host "INFO: uninstalling via: $uninstallString"
                if ($uninstallString -imatch 'msiexec') {
                    # MsiExec-style entry (WiX writes "MsiExec.exe /I{GUID}"):
                    # extract the product code and force a silent uninstall.
                    if ($uninstallString -match '(\{[0-9A-Fa-f\-]+\})') {
                        $productCode = $matches[1]
                        $p = Start-Process -FilePath "msiexec.exe" -ArgumentList "/x$productCode", "/qn", "/norestart" -Wait -PassThru
                        # 0 = success, 3010 = success + reboot required,
                        # 1605 = product not installed (stale entry - acceptable)
                        if (@(0, 3010, 1605) -notcontains $p.ExitCode) {
                            Write-Error "FAIL: msiexec /x$productCode returned $($p.ExitCode)"
                        }
                        Write-Host "PASS: MSI uninstalled (msiexec /x$productCode, exit $($p.ExitCode))"
                        continue
                    }
                }
                # Executable-style entry: take the exe path (quoted or bare),
                # NOT the whole string (that broke with 'file not found').
                if ($uninstallString -match '^\s*"([^"]+)"') { $uninstallExe = $matches[1] }
                elseif ($uninstallString -match '^\s*(\S+)') { $uninstallExe = $matches[1] }
                else { Write-Error "FAIL: cannot parse uninstall string: $uninstallString" }
                $p = Start-Process -FilePath $uninstallExe -ArgumentList "/x", "/qn", "/norestart" -Wait -PassThru
                if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) {
                    Write-Error "FAIL: uninstaller $uninstallExe returned $($p.ExitCode)"
                }
                Write-Host "PASS: MSI uninstalled ($uninstallExe, exit $($p.ExitCode))"
            }
        }
        else {
            Write-Error "FAIL: Could not find uninstall string (checked HKCU, HKLM, HKLM WOW6432Node)"
        }

        # Step 8: Clean staging dir
        Write-Host "[8/9] Cleaning staging directory..."
        Remove-Item -Path $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $WorkDir) {
            Write-Error "FAIL: Staging directory not cleaned"
        }
        Write-Host "PASS: Staging directory cleaned"

        # Step 9: Verify clean state
        Write-Host "[9/9] Verifying clean install state..."
        $installDir = "$env:LOCALAPPDATA\Programs\CloudJump"
        if (Test-Path $installDir) {
            Write-Error "FAIL: Install directory still exists at $installDir"
        }
        Write-Host "PASS: Install directory removed"
    } -ArgumentList $MsiPath, $WorkDir, $ExpectedSha256
}
catch {
    Write-Host "FAIL: smoke test error - $($_.Exception.Message)"
    $script:smokeFailed = $true
}
finally {
    Remove-PSSession $session -ErrorAction SilentlyContinue
    Write-Host "PASS: Session closed"
}

Write-Host ""
if ($script:smokeFailed) {
    Write-Host "=== SMOKE TEST FAILED ==="
    exit 1
}
Write-Host "=== All smoke test checks passed ==="
exit 0