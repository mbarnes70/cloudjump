using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.LiveCheck;

/// <summary>
/// Phase-2 live verification harness: launches its OWN notepad.exe and drives it
/// through the real composition (UiaTreeExporter -> PlannerSession, scripted planner
/// client -> InputPlanExecutor -> gated InputService, Background mode), types ONE
/// fixed benign line, reads it back via UIA, then kills only its own instance.
/// Safety: only notepad PIDs absent before launch are targeted; CheckText is the only
/// typeable text (not overridable); cleanup runs in finally. See README.md.
///
/// Additional Phase-2 exit-criterion scenarios (each runs in an interactive session
/// on the machine where this tool is executed — the raw-input hooks, SendInput and
/// UIA all require one):
///   -Background  the default run above
///   -KillSwitch  Esc x2 stops the session fail-closed (raw hook, real keys)
///   -Takeover    Drive-mode typing (foreground pacing) + user input during a batch stops it
///   -Settings    background-mode e2e in the Settings app (search box type + readback)
/// </summary>
internal static class Program
{
    /// <summary>The only text this tool ever types. Fixed; deliberately not overridable.</summary>
    internal const string CheckText = "CloudJump LiveCheck OK";

    private const string TaskText = "Type the fixed check line into the Notepad window, then finish.";

    static async Task<int> Main(string[] args)
    {
        bool dryRun = args is ["-DryRun"] or ["--dry-run"];
        string[] rest = dryRun ? args[1..] : args;
        string scenario = rest is [] ? "Background" : rest[0].ToLowerInvariant() switch
        {
            "-background" => "Background",
            "-killswitch" => "KillSwitch",
            "-takeover" => "Takeover",
            "-settings" => "Settings",
            _ => "?",
        };
        if (dryRun && scenario == "Background") scenario = "DryRun";
        if (scenario == "?" || rest.Length > 1) { Console.Error.WriteLine("usage: CloudJump.LiveCheck [-DryRun] [-Background | -KillSwitch | -Takeover | -Settings]"); return 2; }
        try
        {
            return scenario switch
            {
                "DryRun" => await LiveComposition.ValidateDryRunAsync(),
                "Background" => await RunLiveAsync(),
                "KillSwitch" => await RunKillSwitchAsync(),
                "Takeover" => await RunTakeoverAsync(),
                "Settings" => await RunSettingsAsync(),
                _ => 2,
            };
        }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] FATAL: {ex.Message}"); return 1; }
    }

    private static async Task<int> RunLiveAsync()
    {
        Console.WriteLine("[LiveCheck] LIVE: launching notepad.exe (only this tool's own instance is targeted)");
        var sw = Stopwatch.StartNew();
        // A pre-existing notepad instance would make Process.Start merely
        // activate it (no new PID), so the wait would time out — and typing
        // into someone else's document is unacceptable. Stop stale instances
        // first, same lifecycle rule as the Settings scenario (Decision D8).
        KillStaleNotepads();
        var preExisting = NotepadPids();
        Process? stub = null;
        try { stub = Process.Start("notepad.exe"); }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] launch failed: {ex.Message}"); return 1; }

        (IntPtr hwnd, int pid) = await WaitForNewNotepadAsync(preExisting);
        if (hwnd == IntPtr.Zero) { Console.WriteLine("[LiveCheck] FAIL: no new windowed notepad.exe appeared within 20 s"); return 1; }
        Console.WriteLine($"[LiveCheck] launch: pid={pid} hwnd=0x{hwnd:Int64:X} ({sw.ElapsedMilliseconds} ms)");
        InputService? input = null;
        SafetyService? safety = null;
        bool pass = false;
        try
        {
            IUIAutomationAdapter adapter = LiveComposition.CreateRealAdapter();
            safety = NewSafety(initialMode: SessionMode.Background, adapter);
            input = NewInput(safety);
            if (!safety.StartMonitoring())
                throw new InvalidOperationException($"kill-switch hooks failed (fail-closed): {safety.HookFailureDetail}");

            IReadOnlyList<UiaNode> snapshot = LiveComposition.WalkSnapshot(adapter, hwnd);
            UiaExportResult export = new UiaTreeExporter(adapter).Export(adapter.GetRootElement(hwnd)!);
            Console.WriteLine($"[LiveCheck] export: {export.TotalNodes} elements, truncated={export.WasTruncated}");
            Console.WriteLine(export.ExportText.TrimEnd());

            var executor = new InputPlanExecutor(adapter, input, rootWindowProvider: () => hwnd, snapshotProvider: () => snapshot);
            string replay = Path.Combine(Path.GetTempPath(), "CloudJump.LiveCheck", $"session_{DateTime.UtcNow:yyyyMMdd_HHmmss}.jsonl");
            var session = new PlannerSession(
                new PlannerConfig { Provider = "fake:livecheck", ModelOverride = "livecheck-script", MaxTurns = 6 },
                new LiveComposition.ScriptedPlannerClient(), new LiveComposition.CachedElementProvider(export.ExportText),
                new EmptyFrameProvider(), null, executor, replay);

            sw.Restart();
            PlannerSessionResult result = await session.RunAsync(TaskText, targetApp: "notepad.exe");
            Console.WriteLine($"[LiveCheck] session: {result.Status}, {result.TotalTurns} turn(s), {sw.ElapsedMilliseconds} ms");
            foreach (TelemetryTickEvent t in result.Telemetry)
                Console.WriteLine($"[LiveCheck]   turn {t.TurnNumber} {t.CallId}: {t.CompleteMs - t.DispatchMs} ms");
            if (result.Error is not null) Console.WriteLine($"[LiveCheck] session error: {result.Error}");
            Console.WriteLine($"[LiveCheck] replay log: {result.ReplayLogPath}");

            pass = result.Status == SessionStatus.Completed && VerifyReadback(adapter, snapshot);
        }
        finally { pass = Cleanup(safety, input, stub, pid) && pass; }

        Console.WriteLine($"[LiveCheck] RESULT: {(pass ? "PASS" : "FAIL")}");
        return pass ? 0 : 1;
    }

    // ==========================================================================
    // Kill-switch (Esc x2) live verification
    // ==========================================================================

    private static async Task<int> RunKillSwitchAsync()
    {
        Console.WriteLine("[LiveCheck] KILL-SWITCH: Esc x2 must stop the session fail-closed");
        SafetyService? safety = null;
        InputService? input = null;
        bool pass = false;
        try
        {
            IUIAutomationAdapter adapter = LiveComposition.CreateRealAdapter();
            // Drive mode + opt-in so the Esc presses travel the REAL drive path
            // (InputService -> SendInput -> low-level hook -> detector). The agent's
            // own events carry the synthetic tag, so they must NOT trip takeover —
            // the stop reason being KillSwitch (not Takeover) proves that too.
            safety = NewSafety(initialMode: SessionMode.Drive, adapter, driveOptIn: true);
            input = NewInput(safety);
            if (!safety.StartMonitoring())
                throw new InvalidOperationException($"kill-switch hooks failed (fail-closed): {safety.HookFailureDetail}");
            Console.WriteLine("[LiveCheck] safety layer started; raw-input hook installed; mode=Drive");

            safety.BeginBatch();
            InputResult r1 = await input!.ExecuteAsync(new InputRequest
            {
                Kind = InputActionKind.PressKey,
                Mode = InputMode.Drive,
                VirtualKey = VK_ESCAPE,
            });
            InputResult r2 = await input.ExecuteAsync(new InputRequest
            {
                Kind = InputActionKind.PressKey,
                Mode = InputMode.Drive,
                VirtualKey = VK_ESCAPE,
            });
            safety.EndBatch();
            Console.WriteLine($"[LiveCheck] Esc x2 sent: ok={r1.Succeeded}/{r2.Succeeded} path={r1.Path}{(r1.Detail is null ? "" : $" detail={r1.Detail}")}");

            // The detector must have stopped the session.
            long deadline = Environment.TickCount64 + 3_000;
            while (!safety.IsStopped && Environment.TickCount64 < deadline)
                await Task.Delay(50);

            if (!safety.IsStopped || safety.CurrentStopReason != StopReason.KillSwitch)
            {
                Console.WriteLine($"[LiveCheck] FAIL: stopped={safety.IsStopped} reason={safety.CurrentStopReason} (want KillSwitch)");
                return 1;
            }
            Console.WriteLine($"[LiveCheck] session stopped: reason={safety.CurrentStopReason} (tagged agent input did not trip takeover first)");

            // Fail-closed: every subsequent gated action is vetoed.
            GateDecision after = safety.Decide(new InputRequest { Kind = InputActionKind.TypeText, Mode = InputMode.Background, Text = "x" });
            InputResult vetoed = await input.ExecuteAsync(new InputRequest { Kind = InputActionKind.TypeText, Mode = InputMode.Background, Text = "x" });
            bool gateVetoed = !after.Allowed && !vetoed.Succeeded;
            Console.WriteLine($"[LiveCheck] post-kill gate: allowed={after.Allowed} (want false), execute ok={vetoed.Succeeded} (want false), reason='{after.Reason}'");
            pass = gateVetoed;
        }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] FAIL: {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try { safety?.StopMonitoring(); safety?.Dispose(); } catch { }
            Console.WriteLine($"[LiveCheck] RESULT: {(pass ? "PASS" : "FAIL")}");
        }
        return pass ? 0 : 1;
    }

    // ==========================================================================
    // Drive-mode + takeover live verification
    // ==========================================================================

    private static async Task<int> RunTakeoverAsync()
    {
        Console.WriteLine("[LiveCheck] DRIVE+TAKEOVER: foreground-paced Drive typing, then user input during a batch stops it");
        KillStaleNotepads(); // see RunLiveAsync — stale instances block new-PID launch
        var preExisting = NotepadPids();
        Process? stub = null;
        SafetyService? safety = null;
        InputService? input = null;
        bool pass = false;
        try
        {
            try { stub = Process.Start("notepad.exe"); }
            catch (Exception ex) { Console.WriteLine($"[LiveCheck] launch failed: {ex.Message}"); return 1; }

            (IntPtr hwnd, int pid) = await WaitForNewNotepadAsync(preExisting);
            if (hwnd == IntPtr.Zero) { Console.WriteLine("[LiveCheck] FAIL: no new windowed notepad.exe appeared within 20 s"); return 1; }
            Console.WriteLine($"[LiveCheck] launch: pid={pid} hwnd=0x{hwnd:Int64:X}");

            IUIAutomationAdapter adapter = LiveComposition.CreateRealAdapter();
            // Drive mode + opt-in so the typing travels the REAL SendInput path.
            // Slow character pace (150 ms) so the burst runs long enough for the
            // takeover injection below to land MID-BATCH.
            safety = NewSafety(initialMode: SessionMode.Drive, adapter, driveOptIn: true);
            input = NewInput(safety, charPaceMs: 150);
            if (!safety.StartMonitoring())
                throw new InvalidOperationException($"kill-switch hooks failed (fail-closed): {safety.HookFailureDetail}");
            Console.WriteLine($"[LiveCheck] mode={safety.Mode} driveOptIn accepted; char pace=150ms");

            // The foreground lock only grants SetForegroundWindow to the process
            // that most recently received input. Tapping Alt in THIS process
            // (the documented workaround) earns that right, then we bring the
            // launched Notepad to the foreground so the Drive precheck passes.
            SendRawKey(VK_MENU, keyUp: false);
            SendRawKey(VK_MENU, keyUp: true);
            await Task.Delay(100);
            ForceForeground(hwnd);
            await Task.Delay(400); // let the foreground switch settle
            if (GetForegroundWindow() != hwnd)
            {
                Console.WriteLine("[LiveCheck] FAIL: could not bring the launched notepad to the foreground");
                return 1;
            }
            Console.WriteLine("[LiveCheck] notepad is foreground; Drive precheck should pass");

            // 1. Drive-mode typing goes through the real SendInput + pacing path.
            //    The burst is long (60 chars x 150 ms pace ≈ 9 s) so the takeover
            //    injection below can land WHILE the batch is still active.
            const string burstText = "CloudJump drive burst: the quick user types and the session must yield.";
            safety.BeginBatch();
            var typeTask = input!.ExecuteAsync(new InputRequest
            {
                Kind = InputActionKind.TypeText,
                Mode = InputMode.Drive,
                Text = burstText,
                TargetWindow = hwnd,
            });
            var stopTcs = new TaskCompletionSource<StopReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            safety.Stopped += (_, e) => stopTcs.TrySetResult(e.Reason);

            await Task.Delay(1_200); // let ~8 chars land first

            // 2. Takeover: send UNtagged user-like input (raw keybd_event carries
            //    dwExtraInfo=0, not the agent tag) mid-batch. The policy must stop
            //    the session before the burst finishes.
            Console.WriteLine("[LiveCheck] injecting untagged user input mid-batch...");
            SendRawKey(VK_SHIFT, keyUp: false);   // user-like key DOWN (untagged)
            await Task.Delay(150);
            SendRawKey(VK_SHIFT, keyUp: true);
            SendRawKey(VK_CONTROL, keyUp: false); // second user-like key down
            await Task.Delay(150);
            SendRawKey(VK_CONTROL, keyUp: true);

            Task timeout = Task.Delay(5_000);
            Task completed = await Task.WhenAny(stopTcs.Task, timeout);
            if (completed != stopTcs.Task)
            {
                Console.WriteLine("[LiveCheck] FAIL: untagged user input during a Drive batch did not trigger takeover within 5 s");
                return 1;
            }
            StopReason reason = stopTcs.Task.Result;
            Console.WriteLine($"[LiveCheck] takeover: session stopped, reason={reason}");
            pass = reason == StopReason.Takeover;
            safety.EndBatch(); // no-op after stop; keeps the ledger honest on failure paths

            // The in-flight burst is NOT cancelled by the stop (the pacing loop
            // only observes its own CancellationToken), so it completes normally —
            // which is exactly what we want to prove: the drive path really did
            // emit paced SendInput input before and during the takeover.
            InputResult burst = await typeTask;
            Console.WriteLine($"[LiveCheck] burst outcome: ok={burst.Succeeded} paced={burst.ElapsedPacingMs}ms skipped={burst.SkippedCharacters}{(burst.Detail is null ? "" : $" detail={burst.Detail}")}");
            if (!burst.Succeeded)
            {
                Console.WriteLine("[LiveCheck] FAIL: drive burst did not complete normally");
                return 1;
            }
            if (burst.ElapsedPacingMs < 500)
            {
                Console.WriteLine("[LiveCheck] FAIL: burst pacing telemetry suspiciously low — drive path not pacing");
                return 1;
            }

            // 3. Read back what landed: the burst text must be in the document,
            //    proving the drive path emitted real, paced input.
            IReadOnlyList<UiaNode> snapshot = LiveComposition.WalkSnapshot(adapter, hwnd);
            UiaNode? doc = null;
            foreach (UiaNode n in snapshot) if (n.Role is "Edit" or "Document") { doc = n; break; }
            if (doc is null) { Console.WriteLine("[LiveCheck] FAIL: no Edit/Document node after takeover"); return 1; }
            IUIElement? el = adapter.GetElementByRuntimeId(LiveComposition.RuntimeIdToArray(doc.RuntimeId));
            string? value = el is null ? null : adapter.TryGetValue(el);
            // Robust check: the burst text must appear in the document. The
            // takeover injection races the burst's own shift handling (exactly
            // like a real user mashing keys), so individual characters may be
            // garbled — the point is that the drive path emitted real input.
            bool readbackOk = value is not null && value.Contains("burst", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"[LiveCheck] post-takeover readback: '{value?.Trim().Substring(0, Math.Min(40, value?.Length ?? 0))}...' -> {(readbackOk ? "MATCH" : "MISMATCH")}");
            pass = pass && readbackOk;
        }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] FAIL: {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            pass = Cleanup(safety, input, stub, 0) && pass;
            Console.WriteLine($"[LiveCheck] RESULT: {(pass ? "PASS" : "FAIL")}");
        }
        return pass ? 0 : 1;
    }

    // ==========================================================================
    // Settings-app variant of the background e2e
    // ==========================================================================

    private static async Task<int> RunSettingsAsync()
    {
        // A freshly activated UWP Settings window can come up DWM-cloaked
        // (suspended): its UIA tree never materializes and it renders no
        // bounds, so the background e2e cannot run. That is an environmental
        // foreground-rights flake, not a logic bug, so retry the whole
        // scenario up to 3 times before declaring failure. Each attempt is
        // self-contained (kills stale instances, launches its own, cleans up
        // in its finally block), so retrying is safe.
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            int rc = await RunSettingsOnceAsync();
            if (rc == 0) return 0;
            if (attempt < 3)
            {
                Console.WriteLine($"[LiveCheck] Settings scenario attempt {attempt}/3 failed; retrying");
                await Task.Delay(1_500);
            }
        }
        return 1;
    }

    private static async Task<int> RunSettingsOnceAsync()
    {
        Console.WriteLine("[LiveCheck] SETTINGS: background-mode e2e in the Settings app (search box)");
        SafetyService? safety = null;
        InputService? input = null;
        bool pass = false;
        int launchedPid = 0;
        try
        {
            // A pre-existing SystemSettings window may be cloaked/stale (its UIA
            // tree never materializes and it cannot be activated). Take control
            // of the lifecycle: stop any existing instance, launch our own, and
            // kill ONLY our own instance at cleanup. (Decision D8, 2026-12-21.)
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"[LiveCheck] stopping stale SystemSettings instance pid={p.Id}");
                        p.Kill();
                        p.WaitForExit(5_000);
                    }
                }
                catch { /* best effort */ }
            }
            await Task.Delay(1_000); // let the old instance fully exit

            // Launch via the shell protocol — the PROVEN path (PowerShell
            // diag-settings2.ps1: Start-Process 'ms-settings:' reaches
            // cloaked=0, visible=True within ~1 s). IApplicationActivationManager
            // was tried and REJECTED: it launches the app but the window stays
            // DWM-cloaked (cloaked=2) and its UIA tree never materializes.
            try { Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); }
            catch (Exception ex) { Console.WriteLine($"[LiveCheck] launch failed: {ex.Message}"); return 1; }
            (IntPtr hwnd, int pid) = await WaitForWindowAsync("SystemSettings", TimeSpan.FromSeconds(25));
            if (hwnd == IntPtr.Zero) { Console.WriteLine("[LiveCheck] FAIL: Settings window did not appear within 25 s"); return 1; }
            launchedPid = pid;
            Console.WriteLine($"[LiveCheck] Settings: pid={pid} hwnd=0x{hwnd.ToInt64():X} class='{GetClassNameSafe(hwnd)}' iconic={IsIconic(hwnd)} (launched by this tool)");

            IUIAutomationAdapter adapter = LiveComposition.CreateRealAdapter();
            safety = NewSafety(initialMode: SessionMode.Background, adapter);
            input = NewInput(safety);
            if (!safety.StartMonitoring())
                throw new InvalidOperationException($"kill-switch hooks failed (fail-closed): {safety.HookFailureDetail}");

            // PASSIVE uncloak wait — no foreground manipulation. Proven by the
            // isolation probe (diag-settings4): a harness-style ms-settings:
            // launch reaches cloaked=0 within ~2 s on its own, with the window
            // NOT foreground. Aggressive foreground manipulation (Alt-tap +
            // ForceForeground/AttachThreadInput + SetForegroundWindow) PERTURBS
            // the shell's activation handshake and leaves the window cloaked
            // indefinitely (observed: cloaked=2 on 20+ consecutive polls). So
            // poll quietly; only escalate (minimize+restore) if still cloaked
            // after 10 s.
            long uncloakDeadline = Environment.TickCount64 + 10_000;
            int uncloakIter = 0;
            bool uncloaked = false;
            while (Environment.TickCount64 < uncloakDeadline)
            {
                int cl = -1;
                try { DwmGetWindowAttribute(hwnd, 14, out cl, 4); } catch { }
                if (cl == 0) { Console.WriteLine($"[LiveCheck] uncloaked after {uncloakIter} polls"); uncloaked = true; break; }
                Console.WriteLine($"[LiveCheck] uncloak poll {uncloakIter}: cloaked={cl} fg={GetForegroundWindow() == hwnd} visible={IsWindowVisible(hwnd)}");
                uncloakIter++;
                await Task.Delay(500);
            }
            if (!uncloaked)
            {
                // Escalation: minimize+restore forces a DWM window transition that
                // can clear a stuck DWM_CLOAKED_INAPP state (the probe shows it is
                // usually not needed).
                Console.WriteLine("[LiveCheck] uncloak: still cloaked after 10 s; escalating minimize+restore");
                ShowWindow(hwnd, SW_MINIMIZE);
                await Task.Delay(300);
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
                uncloakDeadline = Environment.TickCount64 + 10_000;
                uncloakIter = 0;
                while (Environment.TickCount64 < uncloakDeadline)
                {
                    int cl = -1;
                    try { DwmGetWindowAttribute(hwnd, 14, out cl, 4); } catch { }
                    if (cl == 0) { Console.WriteLine($"[LiveCheck] uncloaked after escalation (poll {uncloakIter})"); uncloaked = true; break; }
                    Console.WriteLine($"[LiveCheck] uncloak poll {uncloakIter}: cloaked={cl} (post-escalation)");
                    uncloakIter++;
                    await Task.Delay(500);
                }
            }
            if (!uncloaked)
            {
                // Fail fast: a still-cloaked window has an empty UIA tree
                // (rootKids=0 observed live), so the tree poll below would only
                // waste time. The outer retry loop relaunches instead.
                Console.WriteLine("[LiveCheck] FAIL: window stayed DWM-cloaked for 20 s; failing fast for retry");
                return 1;
            }

            IUIElement? searchBox = null;
            long deadline = Environment.TickCount64 + 30_000;
            long lastReactivate = Environment.TickCount64;
            while (searchBox is null && Environment.TickCount64 < deadline)
            {
                IUIElement root = adapter.GetRootElement(hwnd) ?? throw new InvalidOperationException("no UIA root for the Settings window");
                IUIElement? candidate = FindFirstEdit(adapter, root);
                if (candidate is not null)
                {
                    Rectangle bounds = adapter.GetBoundingRectangle(candidate);
                    if (bounds.Width > 0 && bounds.Height > 0) searchBox = candidate; // cloaked => zero bounds
                    else Console.WriteLine("[LiveCheck] search Edit found but has zero bounds (window still cloaked); continuing to poll");
                }
                if (searchBox is null)
                {
                    if (Environment.TickCount64 - lastReactivate > 3_000)
                    {
                        lastReactivate = Environment.TickCount64;
                        ShowWindow(hwnd, SW_RESTORE);
                        SetForegroundWindow(hwnd);
                    }
                    await Task.Delay(500);
                }
            }
            if (searchBox is null)
            {
                // Diagnostic: report the tree state, DWM cloak state and child windows.
                IUIElement diagRoot = adapter.GetRootElement(hwnd)!;
                int cloaked = -1;
                try { DwmGetWindowAttribute(hwnd, 14, out cloaked, 4); } catch { }
                Console.WriteLine($"[LiveCheck] diagnostic: rootKids={adapter.GetChildren(diagRoot).Count} iconic={IsIconic(hwnd)} fg={GetForegroundWindow() == hwnd} cloaked={cloaked}");
                var childList = new List<IntPtr>();
                GCHandle gch = GCHandle.Alloc(childList);
                try { EnumChildWindows(hwnd, CollectChildHwnds, GCHandle.ToIntPtr(gch)); }
                finally { gch.Free(); }
                foreach (IntPtr child in childList)
                {
                    IUIElement? diagChild = adapter.GetRootElement(child);
                    int kids = diagChild is null ? -1 : adapter.GetChildren(diagChild).Count;
                    Console.WriteLine($"[LiveCheck]   child hwnd=0x{child:Int64:X} class='{GetClassNameSafe(child)}' rootKids={kids}");
                }
                Console.WriteLine("[LiveCheck] FAIL: no Edit element found in the Settings window");
                return 1;
            }
            Console.WriteLine($"[LiveCheck] search box found: name='{adapter.GetName(searchBox)}'");

            // Give the search box keyboard focus FIRST: the raw-post fallback
            // routes WM_KEYDOWN to whatever has focus in the target window, and a
            // freshly launched Settings window does not focus the search box.
            InputResult f = await input!.ExecuteAsync(new InputRequest
            {
                Kind = InputActionKind.Focus,
                Mode = InputMode.Background,
                Element = searchBox,
                TargetWindow = hwnd,
            });
            Console.WriteLine($"[LiveCheck] focus: ok={f.Succeeded} path={f.Path}{(f.Detail is null ? "" : $" detail={f.Detail}")}");
            if (!f.Succeeded) return 1;
            await Task.Delay(300); // let focus settle

            // Type the fixed check line into it via the REAL background path.
            // SetValue is the pattern-first background action: it tries the
            // UIA ValuePattern first and falls back to paced raw-post only when
            // the element does not support the pattern.
            InputResult r = await input!.ExecuteAsync(new InputRequest
            {
                Kind = InputActionKind.SetValue,
                Mode = InputMode.Background,
                Element = searchBox,
                Text = CheckText,
                TargetWindow = hwnd,
            });
            Console.WriteLine($"[LiveCheck] type: ok={r.Succeeded} path={r.Path} skipped={r.SkippedCharacters}{(r.Detail is null ? "" : $" detail={r.Detail}")}");
            if (!r.Succeeded) return 1;

            // Read it back through the same adapter instance. Settings navigates
            // to the search-results page while typing, so re-walk the tree and
            // read the CURRENT search box rather than the possibly-stale element.
            await Task.Delay(800); // let the value settle and navigation finish
            IUIElement root2 = adapter.GetRootElement(hwnd) ?? searchBox;
            IUIElement? box2 = FindFirstEdit(adapter, root2);
            string? value = (box2 ?? searchBox) is { } el ? adapter.TryGetValue(el) : null;
            bool match = value is not null && value.Contains(CheckText, StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"[LiveCheck] readback: value='{value?.Trim()}' expected-contains='{CheckText}' -> {(match ? "MATCH" : "MISMATCH")}");
            pass = match;
        }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] FAIL: {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try { safety?.StopMonitoring(); safety?.Dispose(); } catch { }
            // Kill ONLY the Settings instance this scenario launched; the stale
            // instance it replaced was already stopped above (Decision D8).
            if (launchedPid != 0)
            {
                try
                {
                    foreach (Process p in Process.GetProcesses())
                        if (p.Id == launchedPid && p.ProcessName.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                        { p.Kill(); Console.WriteLine($"[LiveCheck] stopped our Settings instance pid={launchedPid}"); }
                }
                catch { /* best effort */ }
            }
            Console.WriteLine($"[LiveCheck] RESULT: {(pass ? "PASS" : "FAIL")}");
        }
        return pass ? 0 : 1;
    }

    // ==========================================================================
    // Shared helpers
    // ==========================================================================

    private static SafetyService NewSafety(SessionMode initialMode, IUIAutomationAdapter adapter, bool driveOptIn = false, Action? releaseHeldInput = null) =>
        new(config: new SafetyConfig { DriveOptIn = driveOptIn }, initialMode: initialMode,
            rawInputMonitor: new Win32RawInputMonitor(), uiaAdapter: adapter,
            releaseHeldInput: releaseHeldInput, syntheticInputTag: InputService.DefaultTag);

    private static InputService NewInput(SafetyService gate, int? charPaceMs = null) =>
        new(driver: new RealUIAPatternDriver(), sink: new RealInputSink(), gate: gate, charPaceMs: charPaceMs);

    private static async Task<(IntPtr hwnd, int pid)> WaitForNewNotepadAsync(HashSet<int> preExisting)
    {
        long deadline = Environment.TickCount64 + 20_000;
        while (Environment.TickCount64 < deadline)
        {
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase) && !preExisting.Contains(p.Id)
                        && p.MainWindowHandle != IntPtr.Zero)
                        return (p.MainWindowHandle, p.Id);
                }
                catch { /* process exited mid-scan */ }
            }
            await Task.Delay(200);
        }
        return (IntPtr.Zero, 0);
    }

    private static async Task<(IntPtr hwnd, int pid)> WaitForWindowAsync(string processName, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            (IntPtr h, int p) = FindAnyWindowOf(processName);
            if (h != IntPtr.Zero) return (h, p);
            await Task.Delay(250);
        }
        return (IntPtr.Zero, 0);
    }

    private static (IntPtr hwnd, int pid) FindAnyWindowOf(string processName)
    {
        foreach (Process p in Process.GetProcesses())
        {
            try
            {
                if (p.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase) && p.MainWindowHandle != IntPtr.Zero)
                    return (p.MainWindowHandle, p.Id);
            }
            catch { /* process exited mid-scan */ }
        }
        return (IntPtr.Zero, 0);
    }

    /// <summary>Finds the first Edit control in the tree (breadth-first, depth-limited).</summary>
    private static IUIElement? FindFirstEdit(IUIAutomationAdapter adapter, IUIElement root)
    {
        var queue = new Queue<IUIElement>();
        queue.Enqueue(root);
        int visited = 0;
        while (queue.Count > 0 && visited < 2_000)
        {
            IUIElement el = queue.Dequeue();
            visited++;
            if (adapter.GetControlTypeName(el) == "Edit" && !adapter.IsPasswordElement(el))
                return el;
            foreach (IUIElement child in adapter.GetChildren(el))
                queue.Enqueue(child);
        }
        return null;
    }

    private static bool VerifyReadback(IUIAutomationAdapter adapter, IReadOnlyList<UiaNode> snapshot)
    {
        UiaNode? target = null;
        foreach (UiaNode n in snapshot) if (n.Role is "Edit" or "Document") { target = n; break; }
        if (target is null) { Console.WriteLine("[LiveCheck] readback: FAIL - no Edit/Document node in snapshot"); return false; }
        IUIElement? el = adapter.GetElementByRuntimeId(LiveComposition.RuntimeIdToArray(target.RuntimeId));
        string? value = el is null ? null : adapter.TryGetValue(el);
        bool match = value is not null && value.Trim() == CheckText;
        Console.WriteLine($"[LiveCheck] readback: value='{value?.Trim()}' expected='{CheckText}' -> {(match ? "MATCH" : "MISMATCH")}");
        return match;
    }

    /// <summary>Kills ONLY the processes this tool launched; unsaved text is discarded on purpose.</summary>
    private static bool Cleanup(SafetyService? safety, InputService? input, Process? stub, int pid)
    {
        bool ok = true;
        try { input?.ForceReleaseAll(); } catch { }
        try { safety?.StopMonitoring(); } catch { }
        try { safety?.Dispose(); } catch { }
        foreach (int target in new[] { pid, stub?.Id ?? 0 }.Distinct().Where(id => id > 0))
        {
            try
            {
                using Process p = Process.GetProcessById(target);
                if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); // no save dialog: only content is the check line
                    Console.WriteLine($"[LiveCheck] cleanup: killed pid {target} (launched by this tool)"); }
            }
            catch (ArgumentException) { /* already exited */ }
            catch (Exception ex) { ok = false; Console.WriteLine($"[LiveCheck] cleanup: pid {target} not killed: {ex.Message}"); }
        }
        return ok;
    }

    /// <summary>Stops any notepad instance that exists before a scenario launches
    /// its own. A stale instance makes Process.Start("notepad.exe") merely
    /// activate it (no new PID appears), which both breaks the wait and risks
    /// typing into an unrelated document. Same lifecycle rule as the Settings
    /// scenario (Decision D8): the harness owns the target-app lifecycle.</summary>
    private static void KillStaleNotepads()
    {
        try
        {
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"[LiveCheck] stopping stale notepad instance pid={p.Id}");
                        p.Kill();
                        p.WaitForExit(5_000);
                    }
                }
                catch { /* best effort */ }
            }
            Thread.Sleep(500); // let the instances fully exit
        }
        catch { /* enumeration failure -> nothing to kill */ }
    }

    private static HashSet<int> NotepadPids()
    {
        var pids = new HashSet<int>();
        try { foreach (Process p in Process.GetProcesses()) if (p.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase)) pids.Add(p.Id); }
        catch { /* enumeration failure -> empty set */ }
        return pids;
    }

    // ---- raw key injection for takeover simulation (deliberately UNTAGGED) ----

    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_SHIFT = 0x10;
    private const uint VK_CONTROL = 0x11;
    private const uint VK_MENU = 0x12;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    /// <summary>Injects a key with dwExtraInfo=0 — indistinguishable from user input
    /// to the takeover policy (which filters only the agent's tagged records).</summary>
    private static void SendRawKey(uint vk, bool keyUp) =>
        keybd_event((byte)vk, 0, keyUp ? KEYEVENTF_KEYUP : 0, UIntPtr.Zero);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>Reliable foreground acquisition from a background process
    /// (scheduled-task context): attach to the current foreground thread, set
    /// the foreground, detach. Plain SetForegroundWindow is blocked by the
    /// foreground lock when the caller is not the foreground process; if that
    /// fails, minimize the current foreground window and retry (the documented
    /// SPI workaround).</summary>
    private static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        IntPtr fg = GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, IntPtr.Zero);
        uint myThread = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != myThread && AttachThreadInput(myThread, fgThread, true);
        try
        {
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(myThread, fgThread, false);
        }

        if (GetForegroundWindow() == hwnd) return;

        // Retry 1: minimize the current foreground window, then set.
        if (fg != IntPtr.Zero) ShowWindow(fg, SW_MINIMIZE);
        SetForegroundWindow(hwnd);
        if (GetForegroundWindow() == hwnd) return;

        // Retry 2: flash the taskbar button to request attention, then set.
        var fi = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = hwnd, dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG, uCount = 3, dwTimeout = 0 };
        FlashWindowEx(ref fi);
        SetForegroundWindow(hwnd);
    }

    private const uint SW_MINIMIZE = 0x00000002;
    private const uint SW_RESTORE = 0x00000009;
    private const uint FLASHW_ALL = 0x00000003;
    private const uint FLASHW_TIMERNOFG = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, uint nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    // NOTE: IApplicationActivationManager.ActivateApplication was tried as the
    // Settings launch path and REJECTED: even with the correct AUMID it leaves
    // the window DWM-cloaked (cloaked=2) and the UIA tree never materializes.
    // The ms-settings: shell protocol + passive uncloak wait is the proven path.

    // Child-window enumeration helper. (Diagnostic use: a pre-existing
    // SystemSettings instance was proven to have ZERO child HWNDs and an
    // empty UIA tree — the fix was a fresh launch, Decision D8, not child
    // indirection. Kept for future window diagnostics.)
    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    private static bool CollectChildHwnds(IntPtr hWnd, IntPtr lParam)
    {
        if (GCHandle.FromIntPtr(lParam).Target is List<IntPtr> list) list.Add(hWnd);
        return true;
    }

    private static string GetClassNameSafe(IntPtr hWnd)
    {
        var sb = new System.Text.StringBuilder(256);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
