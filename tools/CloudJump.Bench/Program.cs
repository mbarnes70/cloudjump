using System.Text.Json;
using CloudJump.Bench;

// CloudJump.Bench — replay-log latency harness (P2-20).
// Reads Brain replay JSONL files and reports p50/p95/max per clock per path.
// Clocks (DESIGN.md §4.2): observation, transport, inference, dispatch,
// app response, feedback. Derived from telemetry_tick timestamps:
//   observation  = StartMs   - EnqueueMs
//   transport    = FirstTokenMs - StartMs        (only when FirstTokenMs > 0)
//   inference    = LastTokenMs - max(FirstTokenMs, StartMs)
//   dispatch     = DispatchMs - LastTokenMs
//   app response = CompleteMs - DispatchMs
//   feedback     = NOT YET RECORDED by the log (stub — reported as n/a)

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("Usage: dotnet run --project tools/CloudJump.Bench -- <replay.jsonl> [--json]");
    Console.WriteLine("       Multiple .jsonl files are aggregated into one report.");
    return args.Length == 0 ? 1 : 0;
}

var asJson = args.Contains("--json");
var files = args.Where(a => !a.StartsWith('-')).ToList();
if (files.Count == 0)
{
    Console.Error.WriteLine("error: no replay .jsonl files given");
    return 1;
}

var ticks = new List<TickSample>();
var pathByCallId = new Dictionary<string, string>();
var skipped = 0;
foreach (var file in files)
{
    if (!File.Exists(file))
    {
        Console.Error.WriteLine($"error: file not found: {file}");
        return 1;
    }
    var (fileTicks, fileSkipped) = ReplayLogParser.ParseFile(file);
    ticks.AddRange(fileTicks);
    skipped += fileSkipped;
    foreach (var (callId, actionType) in ParseActionPaths(file))
        pathByCallId.TryAdd(callId, actionType);
}

var report = BuildReport(ticks, pathByCallId);
report.SkippedLines = skipped;
report.Files = files;

if (asJson)
    Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
else
    PrintTable(report);
return 0;

static BenchReport BuildReport(List<TickSample> ticks, Dictionary<string, string> pathByCallId)
{
    // A duration is only valid when BOTH endpoint timestamps are present (> 0);
    // ticks with missing clock fields simply contribute fewer samples.
    static void AddIf(long start, long end, List<double> into)
    {
        if (start > 0 && end > 0) into.Add(Math.Max(0, end - start));
    }
    static long Start(TickSample t) => t.FirstTokenMs > 0 ? t.FirstTokenMs : t.StartMs;

    var report = new BenchReport { TickCount = ticks.Count };

    // Overall per-clock samples across every tick.
    var clocks = new Dictionary<string, List<double>>
    {
        ["observation"] = [],
        ["transport"] = [],
        ["inference"] = [],
        ["dispatch"] = [],
        ["app_response"] = [],
    };
    foreach (var t in ticks)
    {
        AddIf(t.EnqueueMs, t.StartMs, clocks["observation"]);
        AddIf(t.StartMs, t.FirstTokenMs, clocks["transport"]);
        AddIf(Start(t), t.LastTokenMs, clocks["inference"]);
        AddIf(t.LastTokenMs, t.DispatchMs, clocks["dispatch"]);
        AddIf(t.DispatchMs, t.CompleteMs, clocks["app_response"]);
    }
    foreach (var (name, samples) in clocks)
        report.Clocks[name] = StatRow.For(name, samples);

    // Per-path (ActionType, joined from dry_run_action via CallId) breakdown.
    foreach (var group in ticks.GroupBy(t => pathByCallId.TryGetValue(t.CallId, out var p) ? p : (t.Path ?? "unknown")))
    {
        var rows = new Dictionary<string, StatRow>();
        var samples = new Dictionary<string, List<double>>
        {
            ["observation"] = [],
            ["transport"] = [],
            ["inference"] = [],
            ["dispatch"] = [],
            ["app_response"] = [],
        };
        foreach (var t in group)
        {
            AddIf(t.EnqueueMs, t.StartMs, samples["observation"]);
            AddIf(t.StartMs, t.FirstTokenMs, samples["transport"]);
            AddIf(Start(t), t.LastTokenMs, samples["inference"]);
            AddIf(t.LastTokenMs, t.DispatchMs, samples["dispatch"]);
            AddIf(t.DispatchMs, t.CompleteMs, samples["app_response"]);
        }
        foreach (var (name, s) in samples)
            rows[name] = StatRow.For(name, s);
        report.Paths[group.Key] = new PathStats { TickCount = group.Count(), Clocks = rows };
    }
    report.Feedback = "n/a — feedback clock is not yet recorded by the replay log (stub)";
    return report;
}

static Dictionary<string, string> ParseActionPaths(string file)
{
    var map = new Dictionary<string, string>();
    foreach (var line in File.ReadLines(file))
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string? Get(string p, string alt)
            {
                if (root.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
                if (root.TryGetProperty(alt, out var v2) && v2.ValueKind == JsonValueKind.String) return v2.GetString();
                return null;
            }
            if (Get("type", "type") == "dry_run_action")
            {
                var callId = Get("CallId", "call_id");
                var actionType = Get("ActionType", "action_type");
                if (callId != null && actionType != null) map.TryAdd(callId, actionType);
            }
        }
        catch (JsonException) { }
    }
    return map;
}

static void PrintTable(BenchReport r)
{
    Console.WriteLine($"CloudJump.Bench — {string.Join(", ", r.Files)}");
    if (r.SkippedLines > 0) Console.WriteLine($"(skipped {r.SkippedLines} unparseable line(s))");
    Console.WriteLine($"\ntelemetry_tick events: {r.TickCount}   feedback: {r.Feedback}\n");

    Console.WriteLine("== All ticks ==");
    Console.WriteLine($"{"clock",-14}{"n",5}{"p50 (ms)",12}{"p95 (ms)",12}{"max (ms)",12}");
    foreach (var row in r.Clocks.Values)
        Console.WriteLine($"{row.Clock,-14}{row.N,5}{row.P50,12:F1}{row.P95,12:F1}{row.Max,12:F1}");

    foreach (var (path, stats) in r.Paths)
    {
        Console.WriteLine($"\n== path: {path} (n={stats.TickCount}) ==");
        Console.WriteLine($"{"clock",-14}{"n",5}{"p50 (ms)",12}{"p95 (ms)",12}{"max (ms)",12}");
        foreach (var row in stats.Clocks.Values)
        {
            if (row.N == 0) { Console.WriteLine($"{row.Clock,-14}{0,5}{"-",12}{"-",12}{"-",12}"); continue; }
            Console.WriteLine($"{row.Clock,-14}{row.N,5}{row.P50,12:F1}{row.P95,12:F1}{row.Max,12:F1}");
        }
    }
}

public sealed record StatRow(string Clock, int N, double P50, double P95, double Max)
{
    public static StatRow For(string clock, List<double> samples)
    {
        var (p50, p95, max) = Percentiles.Summarize(samples);
        return new StatRow(clock, samples.Count, p50, p95, max);
    }
}

public sealed class PathStats
{
    public int TickCount { get; set; }
    public Dictionary<string, StatRow> Clocks { get; set; } = [];
}

public sealed class BenchReport
{
    public List<string> Files { get; set; } = [];
    public int TickCount { get; set; }
    public int SkippedLines { get; set; }
    public string Feedback { get; set; } = "";
    public Dictionary<string, StatRow> Clocks { get; set; } = [];
    public Dictionary<string, PathStats> Paths { get; set; } = [];
}
