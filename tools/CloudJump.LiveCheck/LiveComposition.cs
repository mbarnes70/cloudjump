using System.Text.Json;
using CloudJump.Brain;
using CloudJump.Brain.Planner;
using CloudJump.Core.Settings;
using CloudJump.Input;
using CloudJump.Safety;
using CloudJump.Uia;

namespace CloudJump.LiveCheck;

/// <summary>Composition seams for the harness (frozen projects never modified),
/// the scripted planner client, and the two-stage DryRun validator.</summary>
internal static class LiveComposition
{
    /// <summary>Resolves CloudJump.Uia's INTERNAL RealUIAutomationAdapter by
    /// reflection (read-only; public factory = tracked follow-up). KNOWN BLOCKER:
    /// the ctor's Assembly.Load("UIAutomationClient") fails on .NET 10 — no such
    /// interop exists here and UIA COM has no IDispatch. See README.</summary>
    internal static IUIAutomationAdapter CreateRealAdapter()
    {
        Type? type = typeof(UiaTreeExporter).Assembly
            .GetType("CloudJump.Uia.RealUIAutomationAdapter", throwOnError: false)
            ?? throw new InvalidOperationException("seam missing: internal RealUIAutomationAdapter not found; expose a public factory in CloudJump.Uia");
        try { return Activator.CreateInstance(type, nonPublic: true) as IUIAutomationAdapter
            ?? throw new InvalidOperationException("RealUIAutomationAdapter instantiation failed"); }
        catch (System.Reflection.TargetInvocationException tie)
        {
            Exception inner = tie.InnerException ?? tie;
            throw new InvalidOperationException($"RealUIAutomationAdapter constructor failed: [{inner.GetType().Name}] {inner.Message}", inner);
        }
    }

    /// <summary>Freezes one live tree walk as the executor's snapshot; mirrors
    /// UiaTreeExporter.Walk so #N indices match the exporter's element list.</summary>
    internal static IReadOnlyList<UiaNode> WalkSnapshot(IUIAutomationAdapter adapter, IntPtr hwnd)
    {
        IUIElement root = adapter.GetRootElement(hwnd) ?? throw new InvalidOperationException($"no UIA root for window 0x{hwnd:Int64:X}");
        var nodes = new List<UiaNode>();
        void Walk(IUIElement el, int depth, HashSet<object> visited, UiaTreeWalkOptions o)
        {
            if (!visited.Add(el.NativeHandle) || adapter.IsPasswordElement(el)) return;
            if (!o.IncludeOffscreen && adapter.IsOffscreen(el)) return;
            if (depth > o.MaxDepth || nodes.Count >= o.MaxNodes) return;
            nodes.Add(new UiaNode { Index = nodes.Count + 1, Role = adapter.GetControlTypeName(el), Name = adapter.GetName(el),
                AutomationId = adapter.GetAutomationId(el), RuntimeId = adapter.GetRuntimeIdAsLong(el),
                Bounds = adapter.GetBoundingRectangle(el), IsInteractive = adapter.HasInteractivePatterns(el) });
            foreach (IUIElement child in adapter.GetChildren(el)) { Walk(child, depth + 1, visited, o); if (nodes.Count >= o.MaxNodes) break; }
        }
        Walk(root, 0, new HashSet<object>(), new UiaTreeWalkOptions());
        if (nodes.Count == 0) throw new InvalidOperationException("UIA tree walk produced 0 nodes");
        return nodes;
    }

    internal static int[] RuntimeIdToArray(long runtimeId) => [(int)(runtimeId >> 32), (int)(runtimeId & 0xFFFFFFFF)];
    /// <summary>Deterministic planner stand-in: turn 1 types the fixed check line
    /// into the first typeable text element (Edit = classic Notepad, Document =
    /// Win11 packaged Notepad), turn 2 reports done. The planner LOOP is real; only
    /// the model is scripted, so no model server is needed.</summary>
    internal sealed class ScriptedPlannerClient : IPlannerClient
    {
        private int _turn;

        public Task<PlannerResponse> CompleteAsync(PlannerRequest req, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _turn++;
            ToolCall call = _turn == 1 ? TypeOrDone(req.Messages.Last(m => m.Role == MessageRole.User).Content)
                : new ToolCall($"lc_{_turn}", "done", JsonSerializer.Serialize(new { success = true, summary = "typed the fixed check line" }));
            return Task.FromResult(new PlannerResponse(string.Empty, new[] { call }, "stop", new Usage(0, 0)));
        }

        public Task<ProviderCapabilities> ProbeAsync(CancellationToken ct) => throw new NotSupportedException("scripted client has no provider to probe");

        private static ToolCall TypeOrDone(string elementList)
        {
            foreach (string raw in elementList.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length < 3 || line[0] != '#') continue;
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // Classic Notepad exposes its text area as Edit (50004); the Win11
                // packaged Notepad exposes it as Document (50030). Accept both.
                if (parts.Length >= 2 && (parts[1] == "Edit" || parts[1] == "Document") && int.TryParse(parts[0][1..], out int n))
                    return new ToolCall("lc_1", "type", JsonSerializer.Serialize(new { element = $"#{n}", text = Program.CheckText }));
            }
            return new ToolCall("lc_1", "done", JsonSerializer.Serialize(new { success = false, summary = "no Edit/Document element in the UIA tree; see export above" }));
        }
    }

    /// <summary>Feeds the scripted client the frozen export text (stable #N refs).</summary>
    internal sealed class CachedElementProvider : IElementProvider
    {
        private readonly string _list;
        internal CachedElementProvider(string list) => _list = list;
        public Task<string> GetElementListAsync(CancellationToken ct) => Task.FromResult(_list);
        public Task<int> GetElementCountAsync(CancellationToken ct) => Task.FromResult(_list.Split('\n').Count(l => l.TrimStart().StartsWith("#", StringComparison.Ordinal)));
    }

    private const string SampleExport = "UIA Tree Export: 3 elements\n#1 Window \"Untitled - Notepad\" [id=None] at 0,0 800x600\n#2 Menu \"System\" [id=None] at 0,0 0x0\n#3 Edit \"Text Editor\" [id=1513] at 1,30 798x569";

    private static PlannerRequest SampleRequest() => new([ChatMessage.System("livecheck dry-run"), ChatMessage.User(SampleExport)], "livecheck-script");

    /// <summary>DryRun — no launch, no hooks, no input. Stage 1: composition mechanics
    /// (gate, InputService, executor, session, scripted plan) vs FakeUIAutomationAdapter.
    /// Stage 2: the REAL adapter bridge. Exit 0 = both pass; 3 = stage 1 OK but the real
    /// adapter seam is BLOCKED (current known state); 1 = stage 1 failed.</summary>
    internal static async Task<int> ValidateDryRunAsync()
    {
        Console.WriteLine("[LiveCheck] DRY-RUN stage 1: composition mechanics vs FakeUIAutomationAdapter (no launch, no hooks, no input)");
        bool stage1 = await ValidateCompositionAsync(new FakeUIAutomationAdapter());
        Console.WriteLine("[LiveCheck] DRY-RUN stage 2: real adapter bridge");
        bool stage2;
        try { _ = CreateRealAdapter(); Console.WriteLine("[LiveCheck] stage 2: real adapter constructed"); stage2 = true; }
        catch (Exception ex)
        {
            Console.WriteLine($"[LiveCheck] stage 2: BLOCKED - {ex.Message}");
            Console.WriteLine("[LiveCheck]   frozen-project defect; see README 'Known blocker' — live run not possible until fixed");
            stage2 = false;
        }
        Console.WriteLine($"[LiveCheck] RESULT: DRY-RUN {(stage1 && stage2 ? "PASS" : stage1 ? "BLOCKED (adapter seam)" : "FAIL")}");
        return stage1 && stage2 ? 0 : stage1 ? 3 : 1;
    }

    private static async Task<bool> ValidateCompositionAsync(IUIAutomationAdapter adapter)
    {
        InputService? input = null; // gate policy: pure Decide() calls; nothing dispatched
        using var safety = new SafetyService(config: new SafetyConfig(), initialMode: SessionMode.DryRun, uiaAdapter: adapter,
            releaseHeldInput: () => input?.ForceReleaseAll(), syntheticInputTag: InputService.DefaultTag);
        InputRequest Req(CloudJump.Input.InputMode m) => new() { Kind = InputActionKind.SetValue, Mode = m, Text = Program.CheckText };
        GateDecision dry = safety.Decide(Req(InputMode.Background));
        safety.SetMode(SessionMode.Background);
        GateDecision background = safety.Decide(Req(InputMode.Background));
        GateDecision driveRejected = safety.Decide(Req(InputMode.Drive));
        bool gateOk = !dry.Allowed && background.Allowed && !driveRejected.Allowed;
        Console.WriteLine($"[LiveCheck] gate: dry-run vetoes={!dry.Allowed} (want true), background allows={background.Allowed} (want true), drive-request vetoed={!driveRejected.Allowed} (want true)");

        input = new InputService(new RealUIAPatternDriver(), new RealInputSink(), gate: safety);
        var executor = new InputPlanExecutor(adapter, input, rootWindowProvider: () => IntPtr.Zero, snapshotProvider: () => Array.Empty<UiaNode>());
        string replay = Path.Combine(Path.GetTempPath(), "CloudJump.LiveCheck", $"dryrun_{DateTime.UtcNow:yyyyMMdd_HHmmss}.jsonl");
        var session = new PlannerSession(new PlannerConfig { Provider = "fake:livecheck", ModelOverride = "livecheck-script", MaxTurns = 6 },
            new ScriptedPlannerClient(), new CachedElementProvider(SampleExport), new EmptyFrameProvider(), null, executor, replay);
        Console.WriteLine("[LiveCheck] composition: SafetyService + InputService + InputPlanExecutor + PlannerSession constructed");

        var client = new ScriptedPlannerClient();
        PlannerResponse r1 = await client.CompleteAsync(SampleRequest(), CancellationToken.None);
        PlannerResponse r2 = await client.CompleteAsync(SampleRequest(), CancellationToken.None);
        bool typeOk = r1.ToolCalls is { Count: 1 } c1 && c1[0].Name == "type" && Args(c1[0], out JsonElement a1)
            && a1.GetProperty("element").GetString() == "#3" && a1.GetProperty("text").GetString() == Program.CheckText;
        bool doneOk = r2.ToolCalls is { Count: 1 } c2 && c2[0].Name == "done" && Args(c2[0], out JsonElement a2)
            && a2.GetProperty("success").GetBoolean();
        bool ok = gateOk && typeOk && doneOk;
        Console.WriteLine($"[LiveCheck] plan: turn1 type(#3, '{Program.CheckText}') ok={typeOk}, turn2 done(ok) ok={doneOk}");
        Console.WriteLine($"[LiveCheck] replay log (dry-run artifact): {replay}");
        return ok;
    }

    private static bool Args(ToolCall call, out JsonElement root)
    {
        using JsonDocument d = JsonDocument.Parse(call.JsonArguments);
        root = d.RootElement.Clone();
        return true;
    }
}