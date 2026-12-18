namespace CloudJump.Brain.Planner;

/// <summary>
/// JSON schemas for the nine planner tools (DESIGN.md §6.6).
/// Each schema is a plain JSON-schema string passed to ToolDefinition.
/// </summary>
public static class PlannerTools
{
    public static IReadOnlyList<ToolDefinition> GetAll() => _tools;

    private static readonly ToolDefinition[] _tools =
    [
        new("click", """{"type":"object","properties":{"element":{"type":"string","description":"Element index from the element list, e.g. \"#3\""}},"required":["element"]}"""),
        new("type", """{"type":"object","properties":{"element":{"type":"string","description":"Element index, e.g. \"#3\""},"text":{"type":"string","description":"Text to type"}},"required":["element","text"]}"""),
        new("press", """{"type":"object","properties":{"keys":{"type":"string","description":"Key combination, e.g. \"ctrl+t\", \"enter\", \"tab\""}},"required":["keys"]}"""),
        new("scroll", """{"type":"object","properties":{"element":{"type":"string","description":"Element index, e.g. \"#3\""},"direction":{"type":"string","enum":["up","down"]},"amount":{"type":"integer","description":"Scroll steps (optional)"}},"required":["element","direction"]}"""),
        new("drag", """{"type":"object","properties":{"from":{"type":"string","description":"Source element index"},"to":{"type":"string","description":"Target element index"}},"required":["from","to"]}"""),
        new("open", """{"type":"object","properties":{"target":{"type":"string","description":"URL, file path, or app name"}},"required":["target"]}"""),
        new("wait", """{"type":"object","properties":{"ms":{"type":"integer","description":"Milliseconds to wait"}},"required":["ms"]}"""),
        new("inspect", """{"type":"object","properties":{"element":{"type":"string","description":"Element index, e.g. \"#3\""}},"required":["element"]}"""),
        new("done", """{"type":"object","properties":{"summary":{"type":"string","description":"Summary of what was accomplished"},"success":{"type":"boolean","description":"Whether the task succeeded"}},"required":["summary","success"]}"""),
    ];
}