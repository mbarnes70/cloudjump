using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace CloudJump.Brain.Planner;

public static class LineModeParser
{
    private static readonly Regex ClickRegex = new(@"^\s*click\s+(#\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TypeRegex = new(@"^\s*type\s+(#\d+)\s+""([^""]*)""\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PressRegex = new(@"^\s*press\s+(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ScrollRegex = new(@"^\s*scroll\s+(#\d+)\s+(up|down)(?:\s+(\d+))?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DragRegex = new(@"^\s*drag\s+(#\d+)\s+(#\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OpenRegex = new(@"^\s*open\s+(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WaitRegex = new(@"^\s*wait\s+(\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InspectRegex = new(@"^\s*inspect\s+(#\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DoneRegex = new(@"^\s*done\s+""([^""]*)""\s+(true|false)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static (string ToolName, JsonObject Arguments, string? ElementRef)? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var match = ClickRegex.Match(line); if (match.Success) return ("click", new JsonObject { ["element"] = match.Groups[1].Value }, match.Groups[1].Value);
        match = TypeRegex.Match(line); if (match.Success) return ("type", new JsonObject { ["element"] = match.Groups[1].Value, ["text"] = match.Groups[2].Value }, match.Groups[1].Value);
        match = PressRegex.Match(line); if (match.Success) return ("press", new JsonObject { ["keys"] = match.Groups[1].Value.Trim() }, null);
        match = ScrollRegex.Match(line); if (match.Success) { var element = match.Groups[1].Value; var direction = match.Groups[2].Value.ToLowerInvariant(); var args = new JsonObject { ["element"] = element, ["direction"] = direction }; if (match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out var amount)) args["amount"] = amount; return ("scroll", args, element); }
        match = DragRegex.Match(line); if (match.Success) return ("drag", new JsonObject { ["from"] = match.Groups[1].Value, ["to"] = match.Groups[2].Value }, match.Groups[1].Value);
        match = OpenRegex.Match(line); if (match.Success) return ("open", new JsonObject { ["target"] = match.Groups[1].Value.Trim() }, null);
        // CR-V2 F7: bound the digit run — int.Parse threw OverflowException on long digit
        // strings ("wait 99999999999999"), failing the session with a cryptic message.
        // Overflow clamps to int.MaxValue; the executor's wait-cap validation then rejects
        // it cleanly ("exceeds the 5000ms cap"), keeping Parse free of exceptions.
        match = WaitRegex.Match(line); if (match.Success) { var ms = int.TryParse(match.Groups[1].Value, out var parsedMs) ? parsedMs : int.MaxValue; return ("wait", new JsonObject { ["ms"] = ms }, null); }
        match = InspectRegex.Match(line); if (match.Success) return ("inspect", new JsonObject { ["element"] = match.Groups[1].Value }, match.Groups[1].Value);
        match = DoneRegex.Match(line); if (match.Success) return ("done", new JsonObject { ["summary"] = match.Groups[1].Value, ["success"] = bool.Parse(match.Groups[2].Value) }, null);
        return null;
    }

    public static (string ToolName, JsonObject Arguments, string? ElementRef)? ParseFirst(IEnumerable<string> lines)
    {
        foreach (var line in lines) { var r = Parse(line); if (r.HasValue) return r; }
        return null;
    }
}