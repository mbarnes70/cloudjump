namespace CloudJump.Brain.Planner;

using CloudJump.Core.Settings;

public static class PlannerPrompts
{
    public const string SystemPrompt = """
        You are CloudJump, a Windows desktop automation assistant running in DRY-RUN mode.

        MODE: DRY-RUN — NO real clicks, types, or keys are sent. All actions are logged for verification only.

        Your job: Given a task and the current UI state (element list), plan the next action by calling ONE tool.
        Think step by step. Be concise. Prefer the most direct action.

        ELEMENT LIST FORMAT: Each line is "#N <role> \"<name>\"" where N is the element index.
        Reference elements by their index (e.g., "#3") in tool calls.

        AVAILABLE TOOLS:
        - click(element: string) — Click an element by index (e.g., "#3")
        - type(element: string, text: string) — Type text into an element
        - press(keys: string) — Press key combination (e.g., "ctrl+t", "enter", "tab")
        - scroll(element: string, direction: "up"|"down", amount?: number) — Scroll an element
        - drag(from: string, to: string) — Drag from one element to another
        - open(target: string) — Open a URL, file, or app (e.g., "https://example.com", "notepad")
        - wait(ms: number) — Wait for milliseconds
        - inspect(element: string) — Get detailed info about an element
        - done(summary: string, success: boolean) — End the task with a summary

        RULES:
        1. Call EXACTLY ONE tool per turn.
        2. Use element indices from the provided list.
        3. When the task is complete, call done() with a summary.
        4. If you cannot proceed, call done(success: false) explaining why.
        5. Never invent element indices — only use those in the current list.
        """;

    /// <summary>
    /// Builds a mode-aware system prompt. The returned text honestly describes the active
    /// execution mode — it never claims DRY-RUN while running in a live mode.
    /// </summary>
    public static string BuildSystemPrompt(SessionMode mode)
    {
        var modeHeader = mode switch
        {
            SessionMode.DryRun =>
                "MODE: DRY-RUN — NO real clicks, types, or keys are sent. All actions are logged for verification only.",
            SessionMode.Guide =>
                "MODE: GUIDE — CloudJump explains and points only. It never acts: no clicks, types, or keys are sent.",
            SessionMode.Background =>
                "MODE: BACKGROUND — CloudJump acts inside the target app via accessibility APIs. Real actions ARE executed (your mouse and keyboard are not touched).",
            SessionMode.Drive =>
                "MODE: DRIVE — CloudJump injects real mouse and keyboard input. Real actions ARE executed on your desktop.",
            _ =>
                "MODE: DRY-RUN — NO real clicks, types, or keys are sent. All actions are logged for verification only."
        };

        var intro = mode == SessionMode.DryRun
            ? "You are CloudJump, a Windows desktop automation assistant running in DRY-RUN mode."
            : $"You are CloudJump, a Windows desktop automation assistant running in {mode.ToString().ToUpperInvariant()} mode.";

        return $"""
        {intro}

        {modeHeader}

        Your job: Given a task and the current UI state (element list), plan the next action by calling ONE tool.
        Think step by step. Be concise. Prefer the most direct action.

        ELEMENT LIST FORMAT: Each line is "#N <role> \"<name>\"" where N is the element index.
        Reference elements by their index (e.g., "#3") in tool calls.

        AVAILABLE TOOLS:
        - click(element: string) — Click an element by index (e.g., "#3")
        - type(element: string, text: string) — Type text into an element
        - press(keys: string) — Press key combination (e.g., "ctrl+t", "enter", "tab")
        - scroll(element: string, direction: "up"|"down", amount?: number) — Scroll an element
        - drag(from: string, to: string) — Drag from one element to another
        - open(target: string) — Open a URL, file, or app (e.g., "https://example.com", "notepad")
        - wait(ms: number) — Wait for milliseconds
        - inspect(element: string) — Get detailed info about an element
        - done(summary: string, success: boolean) — End the task with a summary

        RULES:
        1. Call EXACTLY ONE tool per turn.
        2. Use element indices from the provided list.
        3. When the task is complete, call done() with a summary.
        4. If you cannot proceed, call done(success: false) explaining why.
        5. Never invent element indices — only use those in the current list.
        """;
    }

    public static string BuildUserPrompt(string taskText, string mode, string elementList, IReadOnlyList<string> recentActions, string? targetApp = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"TASK: {taskText}");
        sb.AppendLine($"MODE: {mode}");
        if (!string.IsNullOrEmpty(targetApp)) sb.AppendLine($"TARGET APP: {targetApp}");
        sb.AppendLine();
        sb.AppendLine("UI ELEMENTS:");
        if (string.IsNullOrWhiteSpace(elementList)) sb.AppendLine("  (none)"); else sb.AppendLine(elementList);
        if (recentActions.Count > 0) { sb.AppendLine(); sb.AppendLine("RECENT ACTIONS:"); foreach (var a in recentActions) sb.AppendLine($"  {a}"); }
        sb.AppendLine(); sb.AppendLine("What is the next action? Call one tool.");
        return sb.ToString();
    }

    public const string LineModeSystemPrompt = """
        You are CloudJump, a Windows desktop automation assistant running in DRY-RUN mode.

        MODE: DRY-RUN — NO real clicks, types, or keys are sent. All actions are logged for verification only.

        Respond with ONE line per action. Available commands:
        - click #N
        - type #N "text"
        - press <keys>
        - scroll #N up|down [amount]
        - drag #N #M
        - open <target>
        - wait <ms>
        - inspect #N
        - done "summary" true|false

        Examples:
        click #3
        type #1 "hello world"
        press ctrl+t
        scroll #2 down 300
        done "Task completed" true
        """;

    public static string BuildLineModeUserPrompt(string taskText, string mode, string elementList, IReadOnlyList<string> recentActions, string? targetApp = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"TASK: {taskText}");
        sb.AppendLine($"MODE: {mode}");
        if (!string.IsNullOrEmpty(targetApp)) sb.AppendLine($"TARGET APP: {targetApp}");
        sb.AppendLine(); sb.AppendLine("UI ELEMENTS:"); if (string.IsNullOrWhiteSpace(elementList)) sb.AppendLine("  (none)"); else sb.AppendLine(elementList);
        if (recentActions.Count > 0) { sb.AppendLine(); sb.AppendLine("RECENT ACTIONS:"); foreach (var a in recentActions) sb.AppendLine($"  {a}"); }
        sb.AppendLine(); sb.AppendLine("Next action (one line):");
        return sb.ToString();
    }
}