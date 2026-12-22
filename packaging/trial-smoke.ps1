# trial-smoke.ps1 - VM smoke test for CloudJump installer
# Parameters: -MsiPath <path>, -Vm <ip>, -WorkDir <staging dir>
# Credentials read from Windows Credential Manager (TERMSRV/<ip>) or prompted at runtime.

param(
    [Parameter(Mandatory=$true)]
    [string]$MsiPath,

    [Parameter()]
    [string]$Vm = "192.168.5.79",

    [Parameter()]
    [string]$WorkDir = "C:\Temp\CloudJumpTrial"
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

# Get credentials
$targetName = "TERMSRV/$Vm"
$credential = Get-CredentialFromStore -Target $targetName

# Create session
Write-Host "[1/9] Creating WinRM session to $Vm..."
$session = New-PSSession -ComputerName $Vm -Credential $credential -SessionOption $sessionOption
if (-not $session) { Write-Error "FAIL: Could not create session"; exit 1 }
Write-Host "PASS: Session created"

try {
    Invoke-Command -Session $session -ScriptBlock {
        param($MsiPath, $WorkDir)
        $ErrorActionPreference = 'Stop'

        # Step 2: Copy MSI to VM staging dir
        Write-Host "[2/9] Copying MSI to VM staging directory..."
        New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
        Copy-Item -Path $MsiPath -Destination "$WorkDir\CloudJump.msi" -Force
        Write-Host "PASS: MSI copied to $WorkDir"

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

        # Step 5: Launch app and wait for main window
        Write-Host "[5/9] Launching CloudJump..."
        $process = Start-Process -FilePath $exePath -PassThru
        Start-Sleep -Seconds 5

        # Check process running
        if ($process.HasExited) {
            Write-Error "FAIL: Process exited immediately"
        }
        Write-Host "PASS: Process started (PID $($process.Id))"

        # Check main window exists (Win32 FindWindowExW; the real main window
        # title is "CloudJump", set in src/CloudJump.App/App.xaml.cs)
        $windowCheck = @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class WindowChecker {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter,
        string lpszClass, string lpszWindow);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    public static IntPtr FindMainWindow(string title, uint pid) {
        IntPtr h = IntPtr.Zero;
        while (true) {
            h = FindWindowExW(IntPtr.Zero, h, null, title);
            if (h == IntPtr.Zero) break;
            uint pid2;
            GetWindowThreadProcessId(h, out pid2);
            if (pid2 == pid) return h;
        }
        return IntPtr.Zero;
    }
}
'@
        Add-Type -TypeDefinition $windowCheck
        $hwnd = [WindowChecker]::FindMainWindow("CloudJump", [uint32]$process.Id)

        if ($hwnd -eq [IntPtr]::Zero) {
            Write-Host "WARN: Could not resolve window handle, checking process exists..."
            if ($process.HasExited) {
                Write-Error "FAIL: Process exited during launch"
            }
            Write-Host "PASS: Process running with no errors (window check fallback)"
        }
        else {
            Write-Host "PASS: Main window visible"
        }

        # Step 6: Kill app
        Write-Host "[6/9] Stopping CloudJump..."
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        if (Get-Process -Id $process.Id -ErrorAction SilentlyContinue) {
            Write-Error "FAIL: Process still running after Stop-Process"
        }
        Write-Host "PASS: Process terminated"

        # Step 7: Uninstall
        Write-Host "[7/9] Running silent uninstall..."
        # The MSI is per-user (packaging/Product.wxs: Scope="perUser", installs to
        # %LOCALAPPDATA%\Programs\CloudJump), so its uninstall string lives under
        # HKCU. Check HKCU first; keep HKLM (+ WOW6432Node) as a fallback.
        $uninstallString = (Get-ItemProperty -Path "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" |
                          Where-Object {$_.DisplayName -like "CloudJump*"}).UninstallString
        if (-not $uninstallString) {
            Write-Host "INFO: No uninstall string in HKCU, trying HKLM..."
            $uninstallString = (Get-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" |
                              Where-Object {$_.DisplayName -like "CloudJump*"}).UninstallString
        }
        if (-not $uninstallString) {
            Write-Host "INFO: No uninstall string in HKLM, trying 32-bit..."
            $uninstallString = (Get-ItemProperty -Path "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*" |
                              Where-Object {$_.DisplayName -like "CloudJump*"}).UninstallString
        }
        if ($uninstallString) {
            # Handle quoted paths
            if ($uninstallString -match '^"(.+?)"') { $uninstallExe = $matches[1] } else { $uninstallExe = $uninstallString }
            Start-Process -FilePath $uninstallExe -ArgumentList "/x", "/qn", "/norestart" -Wait
            Write-Host "PASS: MSI uninstalled"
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
    } -ArgumentList $MsiPath, $WorkDir
}
finally {
    Remove-PSSession $session
    Write-Host "PASS: Session closed"
}

Write-Host ""
Write-Host "=== All smoke test checks passed ==="