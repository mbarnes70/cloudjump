# e2e-smoke.ps1 - FB-18 functional E2E smoke for CloudJump (REAL user path)
#
# Closes the FB-18 verification gap: exercises type/speak command -> plan ->
# mode/gate -> action execution end-to-end against the built app, and verifies
# Notepad actually opens (process check). Two scenarios:
#
#   A) DryRun (fresh-install default): "open notepad" must produce a recorded
#      plan and execute NOTHING (reproduces the user's FB-18 symptom).
#   B) Background mode: the same command must actually launch Notepad (the
#      fixed user path).
#
# Every step logs a line and contributes to the exit code:
#   exit 0 = all assertions passed
#   exit 1 = at least one assertion failed
#   exit 2 = inconclusive (UIA unavailable / exe missing) - manual steps printed
#
# What the script touches (all outside src/):
#   - %APPDATA%\CloudJump\settings.json        (backed up, rewritten per
#     scenario, restored at the end unless -KeepSettings)
#   - launches/kills CloudJump.App.exe and any Notepad instances it spawns
#   - reads (never writes) %LOCALAPPDATA%\CloudJump\boot.log and
#     %LOCALAPPDATA%\CloudJump\replay\session_*.jsonl as evidence
#
# Why a dummy LLM endpoint (http://127.0.0.1:9/v1) is written into settings:
#   The fresh-install default endpoint is http://192.168.5.70:8096/v1
#   (src/CloudJump.Core/Settings/ConnectionSettings.cs:12) - a dev-LAN box that
#   is unreachable from a user/VM machine, so every planner turn would hang for
#   the full 120 s client timeout (OpenAiCompatibleClient.cs:27, wired at
#   MainWindow.xaml.cs ~:1389). Port 9 (discard) refuses connections instantly,
#   keeping the smoke bounded. This does NOT affect the FB-18 path being
#   tested: the instant-command short-circuit (PlannerSession.cs:107-135) runs
#   BEFORE any provider call, so turn-1 behavior is identical with any endpoint.
#   In both scenarios the session then ends "Failed" on the dummy endpoint -
#   expected and logged, not a product failure for this smoke.
#
# UIA element ids used (all pre-existing, read from MainWindow.xaml):
#   window title "CloudJump"            (App.xaml.cs, anchor appWindow.Title = "CloudJump";)
#   TaskInput   (TextBox, MainWindow.xaml:101)   - command input
#   RunButton   (Button,  MainWindow.xaml:106)   - starts the session
#   StatusLine  (TextBlock, MainWindow.xaml:420) - logged best-effort
# Settings keys used (pre-existing, ConfigStore PascalCase JSON):
#   Mode.DefaultMode          ("DryRun" | "Background")
#   Connections.LlmEndpoint   (pointed at the fail-fast dummy, see above)
# Writing settings.json before launch also avoids the first-run onboarding
# dialog (MainWindow.xaml.cs IsFirstRun() check, ~:201), keeping the run headless.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File packaging\e2e-smoke.ps1
#   powershell -NoProfile -File packaging\e2e-smoke.ps1 -ExePath C:\path\CloudJump.App.exe
#   powershell -NoProfile -File packaging\e2e-smoke.ps1 -Manual   # print manual steps only
#
# NOTE (FB-18 process fix #1): this replaces an earlier placeholder version of
# this file that hardcoded PASS results from "code analysis" without launching
# anything. This version really launches the app, drives the UI, and checks
# processes/files. See docs/FB18-findings.md for the full diagnosis.

param(
    [string]$ExePath = "",
    [switch]$Manual,
    [switch]$KeepSettings,
    [int]$UiTimeoutSec = 60,
    [int]$NotepadTimeoutSec = 30
)

$ErrorActionPreference = 'Stop'
# Last-resort diagnostics: an unhandled exception anywhere below would otherwise
# kill the script silently (the task-runner log only captures flushed pipeline
# output). Log type + message + position, then exit 1 like any failure.
trap {
    Write-Host "  UNHANDLED: $($_.Exception.GetType().FullName): $($_.Exception.Message)"
    Write-Host "  UNHANDLED at: $($_.InvocationInfo.PositionMessage)"
    exit 1
}
$script:failures = 0
$script:stepNo = 0
$script:totalSteps = 0

function Step([string]$desc) {
    $script:stepNo++
    Write-Host ("[{0}/{1}] {2}" -f $script:stepNo, $script:totalSteps, $desc)
}
function Pass([string]$msg) { Write-Host "  PASS: $msg" }
function Fail([string]$msg) { Write-Host "  FAIL: $msg"; $script:failures++ }
function Info([string]$msg) { Write-Host "  INFO: $msg" }

# Read a text file in shared mode. The app's ReplayLogWriter keeps the replay
# file open (FileAccess.Write) for the duration of a session; ReadAllText
# requests FileShare.Read and throws IOException against a live writer. Open
# with FileShare.ReadWrite so we can read concurrently; tolerate transient
# failures (file locked/being rotated) by returning $null and letting the
# caller retry on the next poll.
function Read-SharedText([string]$Path) {
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        try {
            $sr = New-Object System.IO.StreamReader($fs)
            try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
        } finally { $fs.Dispose() }
    } catch {
        return $null
    }
}

# ---------------------------------------------------------------------------
# Paths
# ---------------------------------------------------------------------------
$repoRoot     = Split-Path $PSScriptRoot -Parent
$settingsPath = Join-Path $env:APPDATA 'CloudJump\settings.json'
$localAppDir  = Join-Path $env:LOCALAPPDATA 'CloudJump'
$bootLogPath  = Join-Path $localAppDir 'boot.log'
$replayDir    = Join-Path $localAppDir 'replay'

function Resolve-Exe {
    param([string]$Override)
    if ($Override) { return $Override }
    $candidates = @(
        (Join-Path $PSScriptRoot 'out\publish\CloudJump.App.exe'),
        (Join-Path $repoRoot 'packaging\out\publish\CloudJump.App.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\CloudJump\CloudJump.App.exe')
    )
    # Release build output (version/target-framework specific).
    $rel = Get-ChildItem -Path (Join-Path $repoRoot 'src\CloudJump.App\bin\Release') -Recurse -Filter 'CloudJump.App.exe' -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -match 'win-x64' } | Select-Object -First 1
    if ($rel) { $candidates += $rel.FullName }
    foreach ($c in $candidates) { if ($c -and (Test-Path $c)) { return (Resolve-Path $c).Path } }
    return $null
}

function Print-ManualSteps {
    Write-Host @"

------------------------------------------------------------------------
MANUAL E2E SMOKE STEPS (FB-18) - run these on the VM if automation fails
------------------------------------------------------------------------
1. Build (from repo root):
     dotnet build src\CloudJump.App\CloudJump.App.csproj -c Release
   (exe: src\CloudJump.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\CloudJump.App.exe,
    or the MSI-installed copy at %LOCALAPPDATA%\Programs\CloudJump\CloudJump.App.exe)

2. Ensure CloudJump.App is NOT running. Back up any existing settings:
     copy %APPDATA%\CloudJump\settings.json %APPDATA%\CloudJump\settings.json.bak

3. Scenario A - reproduce FB-18 (fresh-install default = DryRun):
   Write %APPDATA%\CloudJump\settings.json containing exactly:
     {"Mode":{"DefaultMode":"DryRun"},"Connections":{"LlmEndpoint":"http://127.0.0.1:9/v1"}}
   Launch CloudJump.App.exe. Click the task input box (UIA AutomationId
   "TaskInput"), type: open notepad   then click Run (AutomationId "RunButton").
   Wait for the session to finish (StatusLine leaves "running...", <=60 s).
   VERIFY:
     a) Get-Process notepad  -> NO new notepad process (nothing executed).
     b) type %LOCALAPPDATA%\CloudJump\boot.log -> newest "[session]" line says
        "[session] Dry-run execution (mode=DryRun)".
     c) type the newest %LOCALAPPDATA%\CloudJump\replay\session_*.jsonl ->
        contains a ToolCallEvent with "toolName":"open" (the plan WAS recorded).
   Close the app.

4. Scenario B - real execution path (Background mode):
   Rewrite settings.json:
     {"Mode":{"DefaultMode":"Background"},"Connections":{"LlmEndpoint":"http://127.0.0.1:9/v1"}}
   Launch the app, type "open notepad" into TaskInput, click RunButton.
   VERIFY:
     a) Get-Process notepad  -> a NEW notepad process appears within ~30 s.
     b) boot.log newest "[session]" line says "[session] Real execution enabled (mode=Background".
     c) newest replay session_*.jsonl contains "toolName":"open".
   Close the app, then: Stop-Process -Name notepad

5. Restore settings: copy settings.json.bak back (or delete settings.json to
   return to true fresh-install state).

NOTE: with the dummy endpoint the planner's SECOND turn (the real LLM call)
fails fast and the session ends "Failed" in both scenarios - expected here;
the FB-18 assertion is about turn-1 mode gating and execution, which happens
before any provider call (PlannerSession.cs:107-135).
------------------------------------------------------------------------
"@
}

if ($Manual) { Print-ManualSteps; exit 2 }

# ---------------------------------------------------------------------------
# Step 1/8: preflight
# ---------------------------------------------------------------------------
$script:totalSteps = 8
Step "Preflight: locate exe, check app not running, load UIA"

$exe = Resolve-Exe $ExePath
if (-not $exe) {
    Fail "CloudJump.App.exe not found. Build it first: dotnet build src\CloudJump.App\CloudJump.App.csproj -c Release  (or pass -ExePath)"
    Print-ManualSteps
    exit 2
}
Pass "exe: $exe"

$running = Get-Process -Name 'CloudJump.App' -ErrorAction SilentlyContinue
if ($running) {
    Fail "CloudJump.App is already running (PID $($running.Id -join ',')). Close it and re-run; the smoke must not fight a live session."
    exit 1
}
Pass "no CloudJump.App instance running"

try {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Pass "UIAutomation assemblies loaded"
} catch {
    Fail "UIAutomation unavailable on this host: $($_.Exception.Message)"
    Print-ManualSteps
    exit 2
}

# ---------------------------------------------------------------------------
# Step 2/8: snapshot state (settings backup, notepad PIDs, boot.log offset)
# ---------------------------------------------------------------------------
Step "Snapshot: back up settings.json, record notepad PIDs + boot.log offset"

$hadSettings = Test-Path $settingsPath
$settingsBak = "$settingsPath.e2e-bak"
if ($hadSettings) {
    Copy-Item $settingsPath $settingsBak -Force
    Info "backed up existing settings.json -> $settingsBak"
} else {
    Info "no existing settings.json (true fresh-install state); will remove ours at the end"
}

$notepadBefore = @(Get-Process -Name 'notepad' -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
Info "notepad PIDs before: $($notepadBefore -join ',')"

$bootLogOffset = 0
if (Test-Path $bootLogPath) { $bootLogOffset = (Get-Item $bootLogPath).Length }
Info "boot.log offset: $bootLogOffset bytes"

function Get-NewBootLogTail {
    if (-not (Test-Path $bootLogPath)) { return "" }
    $len = (Get-Item $bootLogPath).Length
    if ($len -le $script:lastBootLogOffset) { return "" }
    $fs = [System.IO.File]::Open($bootLogPath, 'Open', 'Read', 'ReadWrite')
    try {
        $fs.Seek($script:lastBootLogOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        $sr = New-Object System.IO.StreamReader($fs)
        try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
    } finally { $fs.Dispose() }
}

function Write-ScenarioSettings([string]$mode) {
    # PascalCase keys: ConfigStore deserializes with System.Text.Json default
    # (no naming policy) + JsonStringEnumConverter (ConfigStore.cs JsonOptions).
    # Missing sections fall back to defaults (ConfigStore.ParseSettings).
    $obj = [ordered]@{
        Mode        = [ordered]@{ DefaultMode = $mode }
        Connections = [ordered]@{ LlmEndpoint = 'http://127.0.0.1:9/v1'; LlmModel = 'qwen4-35b' }
    }
    $json = $obj | ConvertTo-Json -Depth 5
    $dir = Split-Path $settingsPath -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [System.IO.File]::WriteAllText($settingsPath, $json)
    Info "settings.json -> Mode.DefaultMode=$mode, LlmEndpoint=http://127.0.0.1:9/v1 (fail-fast dummy)"
}

function Stop-App([System.Diagnostics.Process]$proc) {
    if ($proc -and -not $proc.HasExited) {
        try { $proc.Kill(); $proc.WaitForExit(10000) | Out-Null } catch { Info "app already exited" }
    }
}

function Invoke-SmokeScenario {
    param(
        [string]$Name,
        [string]$Mode,
        [bool]$ExpectNotepad
    )

    Write-Host ""
    Write-Host "=== Scenario $Name : Mode.DefaultMode=$Mode, expectNotepad=$ExpectNotepad ==="

    $script:lastBootLogOffset = $bootLogOffset
    $startTime = Get-Date

    Write-ScenarioSettings $Mode

    # Launch
    $proc = Start-Process -FilePath $exe -PassThru
    Info "launched CloudJump.App.exe (PID $($proc.Id))"
    $deadline = (Get-Date).AddSeconds(30)
    while (-not $proc.MainWindowHandle -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
    }
    if (-not $proc.MainWindowHandle) {
        Fail "app window never appeared within 30 s"
        Stop-App $proc
        return
    }
    Pass "app window up (handle $($proc.MainWindowHandle))"

    # Find the main window via UIA (title "CloudJump", App.xaml.cs:80)
    $AE = [System.Windows.Automation.AutomationElement]
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'CloudJump')
    $win = $null
    $deadline = (Get-Date).AddSeconds(20)
    while (-not $win -and (Get-Date) -lt $deadline) {
        $win = $AE::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
        if (-not $win) { Start-Sleep -Milliseconds 500 }
    }
    if (-not $win) {
        Fail "UIA: window named 'CloudJump' not found within 20 s"
        Stop-App $proc
        return
    }
    Pass "UIA window found"

    # Task input (AutomationId "TaskInput", MainWindow.xaml:101)
    $idCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TaskInput')
    $taskInput = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $idCond)
    if (-not $taskInput) {
        Fail "UIA: TaskInput element not found (is this the current build?)"
        Stop-App $proc
        return
    }
    $textSet = $false
    try {
        $vp = $taskInput.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        if ($vp) { $vp.SetValue('open notepad'); $textSet = $true; Pass 'TaskInput set via ValuePattern' }
    } catch { }
    if (-not $textSet) {
        # Fallback: focus + synthetic keystrokes (still no Esc -> kill switch safe)
        try {
            Add-Type -AssemblyName System.Windows.Forms
            $taskInput.SetFocus()
            Start-Sleep -Milliseconds 300
            [System.Windows.Forms.SendKeys]::SendWait('open notepad')
            $textSet = $true
            Info 'TaskInput set via SetFocus+SendKeys fallback'
        } catch { }
    }
    if (-not $textSet) {
        Fail 'could not set TaskInput text (neither ValuePattern nor SendKeys worked)'
        Stop-App $proc
        return
    }

    # Run button (AutomationId "RunButton", MainWindow.xaml:106)
    $runCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'RunButton')
    $runButton = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $runCond)
    if (-not $runButton) {
        Fail 'UIA: RunButton element not found'
        Stop-App $proc
        return
    }
    try {
        $inv = $runButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $inv.Invoke()
        Pass 'RunButton invoked (session started)'
    } catch {
        Fail "RunButton invoke failed: $($_.Exception.GetType().FullName): $($_.Exception.Message)"
        Stop-App $proc
        return
    }

    # Wait for session end: newest replay file gains a session_end event line
    # (wire discriminator "type":"session_end" -- ReplayEvents.cs JsonDerivedType;
    #  the CLR type name SessionEndEvent never appears in the JSONL)
    $sessionDone = $false
    $deadline = (Get-Date).AddSeconds($UiTimeoutSec)
    $replayFile = $null
    while ((Get-Date) -lt $deadline -and -not $sessionDone) {
        Start-Sleep -Seconds 2
        $cand = Get-ChildItem -Path $replayDir -Filter 'session_*.jsonl' -ErrorAction SilentlyContinue |
                Where-Object { $_.LastWriteTime -ge $startTime } |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($cand) {
            $replayFile = $cand.FullName
            # The app's ReplayLogWriter holds the file open while the session runs
            # (StreamWriter, disposed at session end). ReadAllText requests
            # FileShare.Read and would throw IOException against a live writer --
            # read in shared mode and tolerate transient failures instead.
            $content = Read-SharedText $cand.FullName
            if ($content -and $content -match '"type"\s*:\s*"session_end"|SessionEndEvent') { $sessionDone = $true }
        }
    }

    # Best-effort StatusLine read for the log
    try {
        $slCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'StatusLine')
        $sl = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $slCond)
        if ($sl) { Info "StatusLine: '$($sl.Current.Name)'" }
    } catch { }

    # --- Assertions -------------------------------------------------------
    if ($sessionDone) { Pass "session finished (SessionEndEvent in replay log)" }
    else { Fail "session did not finish within $UiTimeoutSec s" }

    if ($replayFile) {
        Info "replay: $replayFile"
        $rc = Read-SharedText $replayFile
        if (-not $rc) { Fail "could not read replay file $replayFile (locked?)" }
        elseif ($rc -match '"toolName"\s*:\s*"open"') { Pass 'plan recorded: tool_call "open" present in replay log' }
        else { Fail 'no "open" tool_call in replay log (plan was not recorded?)' }
        if ($rc -and $rc -match '"status"\s*:\s*"(\w+)"') { Info "session end status: $($Matches[1]) (Failed is EXPECTED with the dummy endpoint)" }
    } else {
        Fail 'no replay session file produced'
    }

    $tail = Get-NewBootLogTail
    if ($ExpectNotepad) {
        if ($tail -match 'Real execution enabled \(mode=Background') { Pass 'boot.log: Real execution enabled (mode=Background)' }
        else { Fail "boot.log lacks 'Real execution enabled (mode=Background'; tail: $($tail.Substring(0, [Math]::Min(300, $tail.Length)))" }
    } else {
        if ($tail -match 'Dry-run execution \(mode=DryRun\)') { Pass 'boot.log: Dry-run execution (mode=DryRun)' }
        else { Fail "boot.log lacks 'Dry-run execution (mode=DryRun)'; tail: $($tail.Substring(0, [Math]::Min(300, $tail.Length)))" }
    }

    # Notepad process check
    if ($ExpectNotepad) {
        $np = $null
        $deadline = (Get-Date).AddSeconds($NotepadTimeoutSec)
        while (-not $np -and (Get-Date) -lt $deadline) {
            $np = Get-Process -Name 'notepad' -ErrorAction SilentlyContinue |
                  Where-Object { $notepadBefore -notcontains $_.Id } | Select-Object -First 1
            if (-not $np) { Start-Sleep -Seconds 1 }
        }
        if ($np) { Pass "Notepad OPENED (new PID $($np.Id)) - action actually executed" }
        else { Fail "Notepad did NOT open within $NotepadTimeoutSec s - execution path broken" }
    } else {
        Start-Sleep -Seconds 5
        $npNew = @(Get-Process -Name 'notepad' -ErrorAction SilentlyContinue |
                   Where-Object { $notepadBefore -notcontains $_.Id })
        if ($npNew.Count -eq 0) { Pass 'Notepad did NOT open (correct for DryRun - nothing executed)' }
        else { Fail "DryRun executed anyway! new notepad PID(s): $($npNew.Id -join ',')" }
    }

    Stop-App $proc
    $script:bootLogOffset = if (Test-Path $bootLogPath) { (Get-Item $bootLogPath).Length } else { 0 }
}

# ---------------------------------------------------------------------------
# Step 3/8: Scenario A - DryRun reproduces FB-18
# ---------------------------------------------------------------------------
Step "Scenario A: DryRun (fresh-install default) - plan recorded, NOTHING executes"
Invoke-SmokeScenario -Name 'A' -Mode 'DryRun' -ExpectNotepad $false

# ---------------------------------------------------------------------------
# Step 4/8: Scenario B - Background mode actually executes
# ---------------------------------------------------------------------------
Step "Scenario B: Background mode - 'open notepad' must launch Notepad"
Invoke-SmokeScenario -Name 'B' -Mode 'Background' -ExpectNotepad $true

# ---------------------------------------------------------------------------
# Step 5/8: cleanup notepad instances spawned by the smoke
# ---------------------------------------------------------------------------
Step "Cleanup: kill Notepad instances spawned during the smoke"
$npNew = @(Get-Process -Name 'notepad' -ErrorAction SilentlyContinue |
           Where-Object { $notepadBefore -notcontains $_.Id })
if ($npNew.Count -gt 0) {
    $npNew | Stop-Process -Force
    Pass "killed notepad PID(s): $($npNew.Id -join ',')"
} else {
    Pass 'no leftover notepad instances'
}

# ---------------------------------------------------------------------------
# Step 6/8: restore settings.json
# ---------------------------------------------------------------------------
Step "Restore settings.json"
if (-not $KeepSettings) {
    if ($hadSettings) {
        Copy-Item $settingsBak $settingsPath -Force
        Remove-Item $settingsBak -Force
        Pass "restored original settings.json from backup"
    } elseif (Test-Path $settingsPath) {
        Remove-Item $settingsPath -Force
        Pass "removed smoke settings.json (returned to true fresh-install state)"
    }
} else {
    Info '-KeepSettings: settings.json left as Scenario B wrote it (delete manually to restore)'
}

# ---------------------------------------------------------------------------
# Step 7/8: evidence pointers
# ---------------------------------------------------------------------------
Step "Evidence locations (inspect after the run)"
Info "boot.log:  $bootLogPath"
Info "replay:    $replayDir\session_*.jsonl"
if (Test-Path $settingsPath) { Info "settings:  $settingsPath" }

# ---------------------------------------------------------------------------
# Step 8/8: summary
# ---------------------------------------------------------------------------
Step "Summary"
if ($script:failures -eq 0) {
    Write-Host ""
    Write-Host "E2E SMOKE RESULT: PASS ($script:stepNo steps, 0 failures)"
    Write-Host "FB-18 path verified: DryRun records the plan and executes nothing; Background executes for real."
    exit 0
} else {
    Write-Host ""
    Write-Host "E2E SMOKE RESULT: FAIL ($script:failures failing assertion(s) out of $script:stepNo steps)"
    exit 1
}