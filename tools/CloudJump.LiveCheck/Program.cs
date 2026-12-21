using System.Diagnostics;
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
/// </summary>
internal static class Program
{
    /// <summary>The only text this tool ever types. Fixed; deliberately not overridable.</summary>
    internal const string CheckText = "CloudJump LiveCheck OK";

    private const string TaskText = "Type the fixed check line into the Notepad window, then finish.";

    static async Task<int> Main(string[] args)
    {
        bool dryRun = args is ["-DryRun"] or ["--dry-run"];
        if (args.Length > (dryRun ? 1 : 0)) { Console.Error.WriteLine("usage: CloudJump.LiveCheck [-DryRun]"); return 2; }
        try { return dryRun ? await LiveComposition.ValidateDryRunAsync() : await RunLiveAsync(); }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] FATAL: {ex.Message}"); return 1; }
    }

    private static async Task<int> RunLiveAsync()
    {
        Console.WriteLine("[LiveCheck] LIVE: launching notepad.exe (only this tool's own instance is targeted)");
        var sw = Stopwatch.StartNew();
        var preExisting = NotepadPids();
        Process? stub = null;
        try { stub = Process.Start("notepad.exe"); }
        catch (Exception ex) { Console.WriteLine($"[LiveCheck] launch failed: {ex.Message}"); return 1; }

        IntPtr hwnd = IntPtr.Zero;
        int pid = 0;
        long deadline = Environment.TickCount64 + 10_000;
        while (hwnd == IntPtr.Zero && Environment.TickCount64 < deadline)
        {
            foreach (Process p in Process.GetProcesses())
            {
                try { if (p.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase) && !preExisting.Contains(p.Id)
                    && p.MainWindowHandle != IntPtr.Zero) { hwnd = p.MainWindowHandle; pid = p.Id; } }
                catch { /* process exited mid-scan */ }
                if (hwnd != IntPtr.Zero) break;
            }
            if (hwnd == IntPtr.Zero) await Task.Delay(200);
        }
        if (hwnd == IntPtr.Zero) { Console.WriteLine("[LiveCheck] FAIL: no new windowed notepad.exe appeared within 10 s"); return 1; }
        Console.WriteLine($"[LiveCheck] launch: pid={pid} hwnd=0x{hwnd:Int64:X} ({sw.ElapsedMilliseconds} ms)");
        InputService? input = null;
        SafetyService? safety = null;
        bool pass = false;
        try
        {
            IUIAutomationAdapter adapter = LiveComposition.CreateRealAdapter();
            safety = new SafetyService(config: new SafetyConfig(), initialMode: SessionMode.Background,
                rawInputMonitor: new Win32RawInputMonitor(), uiaAdapter: adapter,
                releaseHeldInput: () => input?.ForceReleaseAll(), syntheticInputTag: InputService.DefaultTag);
            input = new InputService(driver: new RealUIAPatternDriver(), sink: new RealInputSink(), gate: safety);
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

    /// <summary>Kills ONLY the notepad processes this tool launched; unsaved text is discarded on purpose.</summary>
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

    private static HashSet<int> NotepadPids()
    {
        var pids = new HashSet<int>();
        try { foreach (Process p in Process.GetProcesses()) if (p.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase)) pids.Add(p.Id); }
        catch { /* enumeration failure -> empty set */ }
        return pids;
    }
}