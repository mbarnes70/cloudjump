namespace CloudJump.Brain.Planner;

public sealed class PlannerConfig
{
    public required string Provider { get; init; }
    public string? ModelOverride { get; init; }
    public int MaxTurns { get; init; } = 25;
    public string ReasoningEffort { get; init; } = "none";
    public int? DeepThinkLevel { get; init; }
    public float Temperature { get; init; } = 0.1f;
    public int MaxTokens { get; init; } = 2048;
    public string? ReplayLogPath { get; init; }

    public static PlannerConfig CreateQwen4Default() => new()
    {
        Provider = "openai-compatible:http://192.168.5.70:8096/v1",
        ModelOverride = "Qwen4-35B-A3B",
        ReasoningEffort = "none",
        MaxTurns = 25,
        Temperature = 0.1f,
        MaxTokens = 2048
    };

    public static PlannerConfig CreateFake(string model = "test-model") => new()
    {
        Provider = $"fake:{model}",
        ModelOverride = model,
        ReasoningEffort = "none",
        MaxTurns = 25,
        Temperature = 0.1f,
        MaxTokens = 2048
    };

    public string GetEffectiveReasoningEffort() => DeepThinkLevel.HasValue && DeepThinkLevel.Value > 0 ? "high" : ReasoningEffort;
}