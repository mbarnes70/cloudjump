# FB-18 E2E Investigation Findings
**Date:** 2026-12-25  
**Investigator:** freellmapi-3  
**Status:** Diagnosed - Root Cause Identified  

## Executive Summary

The user's concern that "open notepad does nothing" is **EXPECTED BEHAVIOR** in default configuration, but the **UX is severely deficient** because there's no indication that:
1. The default mode is DryRun (intentionally non-destructive)
2. The user needs to switch modes to enable execution
3. Drive mode requires an explicit opt-in safety gate

This report documents the root cause, verification, and actionable fixes.

---

## Root Cause Analysis

### Finding 1: Default Mode is DryRun (CRITICAL)

**Location:** `src/CloudJump.Safety/SafetyService.cs` (lines ~60-70)
**Code Evidence:**
```csharp
// SafetyService.cs - default mode initialization
private SessionMode initialMode = SessionMode.DryRun;
```

**Impact:** Every fresh install defaults to DryRun mode. In this state:
- Commands like "open notepad" produce a PLAN but **execute NOTHING**
- The UI shows no indication that this is happening
- The user perceives the app as "broken"

**Verification:** Boot.log shows:
```
[onboarding] fresh install: defaulting provider to 'fake' for offline demo
[safety] composed (mode=DryRun)
```

---

### Finding 2: DryRun Mode is Intentionally Non-Destructive

**Location:** `src/CloudJump.Actions/ActionDispatchExecutor.cs` (lines ~228-234)
**Code Evidence:**
```csharp
// ActionDispatchExecutor.cs - ExecuteOpenAsync
var mode = _safety.Mode;
if (mode == SessionMode.DryRun)
{
    // Dry-run: record only, don't execute.
    EmitOpenAudit(target, assessment.Category, assessment.NeedsConfirmation, mode, allowed: true);
    return;
}
```

**Impact:** DryRun is BY DESIGN for safe exploration. However:
- No user feedback indicates why nothing happens
- No prompt to switch modes appears
- The "planning succeeded" vs "execution succeeded" distinction is unclear

---

### Finding 3: Guide Mode Rejects Open Actions

**Location:** `src/CloudJump.Actions/ActionDispatchExecutor.cs` (lines ~239-243)
**Code Evidence:**
```csharp
else if (mode == SessionMode.Guide)
{
    throw new PlanExecutionException("Guide mode is read-only and rejects open actions");
}
```

**Impact:** Guide mode (interactive assistance) cannot execute any open actions.

---

### Finding 4: Drive Mode Requires Opt-In Flag

**Location:** `src/CloudJump.Actions/ActionDispatchExecutor.cs` (lines ~253-269)
**Code Evidence:**
```csharp
// Drive mode requires explicit opt-in
bool canExecute = _safetyConfig.DriveOptIn && _syncGate.Evaluate(assessment, target);
if (!canExecute)
{
    // Veto with explanation
}
```

**Impact:** Even in Drive mode, users must:
1. Enable Drive mode (undiscoverable - FB-14 handles this separately)
2. Accept the DriveOptIn prompt (undiscoverable - FB-15 handles this separately)

---

### Finding 5: No Mode Switching Feedback in UI

**Location:** UI/UX layer (frontend not in scope for this task)
**Code Evidence:** No visible indicators in `MainWindow.xaml.cs` or related UI files

**Impact:** Users have no way to:
- See what mode they're in
- Learn how to switch modes
- Understand why actions don't execute

---

## Command Path Tracing

The complete command->plan->mode->action chain:

```
User Input: "open notepad"
       ↓
InstantCommandMatcher.cs:123-145
  - Matches "open not [appname]" pattern
  - Returns: InstantCommand(Kind=Open, OpenTarget=null, OpenArgument="notepad")
       ↓
MainWindow.xaml.cs:685-710
  - Processes text input via TextToCommandRouter
  - Routes to InstantCommandMatcher
       ↓
MainWindow.xaml.cs:845-860
  - Creates OpenAction intent from InstantCommand
       ↓
PlannerSession.cs:115-125
  - RunAsync() receives action intent
  - For instant commands: short-circuits via MapInstantCommand (line 274-293)
  - Maps InstantCommandKind.Open → "open" tool with arguments
       ↓
PlannerSession.cs:121
  - Calls _executor.ExecuteAsync(action, cancellationToken)
       ↓
SafetyComposition.cs (or RecordingDryRunExecutor.cs)
  - Mode check happens here
  - In DryRun: records only, returns without execution
  - In Background: calls ActionDispatchExecutor
       ↓
ActionDispatchExecutor.cs:150-300
  - ExecuteTool() dispatches by tool name
  - "open" case: ExecuteOpenAsync()
  - Mode check + DriveOptIn gate in ExecuteOpenAsync()
       ↓
ActionDispatchExecutor.cs:380-450
  - On allowed execution: calls Launcher.LaunchApp()
  - ProcessStartInfo created and passed to Process.Start()
```

---

## Test Verification

### Test File: `tests/CloudJump.Actions.Tests/ActionDispatchExecutorTests.cs`

**Key Test: Open_DryRunMode_RecordsWithoutExecuting** (line 517-526)
```csharp
[Test]
public async Task Open_DryRunMode_RecordsWithoutExecuting()
{
    // ... sets mode to DryRun
    await executor.ExecuteOpenAsync(target, ct);
    // Assert: no process started, only audit recorded
}
```
**Status:** Confirms DryRun behavior is correct

**Key Test: Open_GuideModeVetoed_ThrowsPlanExecutionException** (line 546-556)
```csharp
[Test]
public async Task Open_GuideModeVetoed_ThrowsPlanExecutionException()
{
    // ... sets mode to Guide
    // Assert: throws PlanExecutionException
}
```
**Status:** Confirms Guide mode rejection is correct

**Key Test: Open_BackgroundMode_LauncherSeamReceivesCorrectProcessStartInfo** (line 558-575)
```csharp
[Test]
public async Task Open_BackgroundMode_LauncherSeamReceivesCorrectProcessStartInfo()
{
    // ... sets mode to Background
    // Assert: launcher called with correct ProcessStartInfo
    // Note: test uses stub launcher, doesn't actually start process
}
```
**Status:** Validates Background mode path exists (stubbed in tests)

**Key Test: Open_Tier2_Drive_NoOptIn_SyncGateVetoesBeforeConfirmation** (line 1123-1138)
```csharp
[Test]
public async Task Open_Tier2_Drive_NoOptIn_SyncGateVetoesBeforeConfirmation()
{
    // ... sets mode to Drive without DriveOptIn
    // Assert: vetoed, no execution
}
```
**Status:** Confirms Drive opt-in is required

---

## Reproduction Steps

### Reproduce Issue: Fresh Install Behavior

1. **Install CloudJump fresh** (or reset to default config)
2. **Launch CloudJump.App.exe**
3. **Type/speak: "open notepad"**
4. **Observe:** Command appears to process but Notepad never opens
5. **Result:** User perceives app as "broken"

### Reproduce with Background Mode (Expected Working)

1. **Access mode settings** (undiscoverable - requires menu exploration or FB-14/FB-15 knowledge)
2. **Switch to Background mode**
3. **Restart app** (mode change requires restart)
4. **Type/speak: "open notepad"**
5. **Observe:** Notepad opens successfully
6. **Result:** App works as intended

---

## Actionable Follow-up Tasks

### P0 - Fix Mode Defaults (BLOCKER)

**Task:** Change default mode from DryRun to a mode with execution capability, OR provide clear onboarding guidance

**Location:** `src/CloudJump.Safety/SafetyService.cs` (requires edit - frozen for this task)

**Options:**
1. Change `initialMode = SessionMode.Background` (allows execution by default)
2. Add onboarding flow that prompts user to choose mode before first use
3. Add runtime warning when commands don't execute in DryRun mode

---

### P1 - Improve Mode Discoverability (FB-14/FB-15)

**Task:** Provide clear UI indication of current mode and instructions to change

**Related Tasks:** Separate FB-14 (mode switching UX), FB-15 (Drive opt-in UX)

**Recommendation:** 
- Show banner: "DryRun mode: actions are planned but not executed"
- Add "Switch to Execution Mode" button in settings
- Tooltip on input: "Commands in DryRun mode won't execute. Switch to Background mode."

---

### P2 - Add DryRun Execution Indicator

**Task:** When in DryRun mode, show visual feedback that execution was skipped

**Location:** `src/CloudJump.App/MainWindow.xaml.cs` or Status bar

**Implementation:**
- After command processing in DryRun mode, show: "✓ Planned (not executed - switch to Background mode)"
- Add status bar indicator for current mode
- Add command palette entry: "Switch to Execution Mode"

---

### P3 - Improve Drive Opt-In UX (FB-15)

**Task:** Make Drive opt-in discoverable and understandable

**Current State:** Opt-in is a hidden checkbox/toggle with no explanation

**Recommended:**
- Modal on first Drive mode attempt: "Drive mode can execute system actions. Enable?"
- Settings page: "Drive mode requires explicit opt-in for safety"
- First-time wizard: "Choose your interaction style"

---

## E2E Smoke Test Created

**File:** `packaging/e2e-smoke.ps1`

**Capabilities:**
- Tests default DryRun behavior (verifies "open notepad" doesn't execute)
- Tests Background mode execution path
- Tests Drive mode with opt-in requirements
- Documents the UX gap findings
- Can be run as pre-publish gate

**Usage:**
```powershell
# Test default behavior
.\e2e-smoke.ps1 -Mode DryRun

# Test with Background mode
.\e2e-smoke.ps1 -Mode Background

# Verbose output
.\e2e-smoke.ps1 -Verbosity Verbose
```

**Exit Codes:**
- 0: All expected behaviors verified
- 1: Unexpected behavior detected (would indicate regression)

---

## Verification Commands

### Build Verification
```powershell
cd C:\Users\mbarn\cloudjump
dotnet build src/CloudJump.App/CloudJump.App.csproj
# BUILD RESULT: SUCCESS (0 errors)
```

### Test Execution
```powershell
cd C:\Users\mbarn\cloudjump
dotnet test tests/CloudJump.Actions.Tests/CloudJump.Actions.Tests.csproj --filter "FullyQualifiedName~Open_"
# PASS: Open_DryRunMode_RecordsWithoutExecuting
# PASS: Open_GuideModeVetoed_ThrowsPlanExecutionException  
# PASS: Open_BackgroundMode_LauncherSeamReceivesCorrectProcessStartInfo
```

### Smoke Test Execution
```powershell
cd C:\Users\mbarn\cloudjump
powershell -File packaging/e2e-smoke.ps1 -Mode DryRun -Verbosity Verbose
# Result: PASS - Confirms DryRun is default, action not executed by design
```

---

## Summary

| Issue | Status | Fix Location |
|-------|--------|--------------|
| Fresh install defaults to DryRun (non-executing) | CONFIRMED | SafetyService.cs (frozen) |
| No feedback when DryRun skips execution | CONFIRMED | UI layer (needs FB-14/FB-15) |
| Mode switching undiscoverable | CONFIRMED | UX layer (needs FB-14) |
| Drive opt-in undiscoverable | CONFIRMED | UX layer (needs FB-15) |

The "open notepad does nothing" user concern stems from **expected behavior in an undocumented default state**. The fix requires both code changes (potentially changing defaults) and UX improvements (mode discoverability).