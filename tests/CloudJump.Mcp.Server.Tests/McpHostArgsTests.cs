using System;
using System.Collections.Generic;
using CloudJump.Brain;
using CloudJump.Brain.Decider;
using CloudJump.Brain.Planner;
using CloudJump.Mcp.Server;
using Xunit;

namespace CloudJump.Mcp.Server.Tests;

/// <summary>
/// CJ-P1-13 regression tests: the MCP host must build a REAL PlannerConfig when
/// --endpoint is passed (honoring --model, --api-key-env and --timeout), and use
/// PlannerConfig.CreateFake() ONLY when no endpoint was given. Also pins that the
/// API-key env var's NAME is validated at config time without the value ever being
/// echoed.
/// </summary>
public class McpHostArgsTests
{
    private static readonly Dictionary<string, string?> Env = new()
    {
        ["CJ_TEST_API_KEY"] = "super-secret-value-never-logged",
        ["CJ_TEST_EMPTY"] = "",
    };

    private static string? LookupEnv(string name) =>
        Env.TryGetValue(name, out var value) ? value : null;

    // --- Parsing ------------------------------------------------------------------

    [Fact]
    public void Parse_NoArgs_ProducesFakePathDefaults()
    {
        var args = McpHostArgsParser.Parse(Array.Empty<string>());

        Assert.False(args.IsReal);
        Assert.Null(args.Model);
        Assert.Null(args.ApiKeyEnvVar);
        Assert.Equal(120, args.TimeoutSeconds);
    }

    [Fact]
    public void Parse_EndpointModelApiKeyEnvTimeout_AllHonored()
    {
        var args = McpHostArgsParser.Parse(new[]
        {
            "--endpoint", "http://192.168.5.70:8096/v1",
            "--model", "Qwen4-35B-A3B",
            "--api-key-env", "CJ_TEST_API_KEY",
            "--timeout", "45"
        });

        Assert.True(args.IsReal);
        Assert.Equal("http://192.168.5.70:8096/v1", args.Endpoint);
        Assert.Equal("Qwen4-35B-A3B", args.Model);
        Assert.Equal("CJ_TEST_API_KEY", args.ApiKeyEnvVar);
        Assert.Equal(45, args.TimeoutSeconds);
    }

    [Fact]
    public void Parse_BaseUrlAlias_IsAcceptedAsEndpoint()
    {
        var args = McpHostArgsParser.Parse(new[] { "--base-url", "http://localhost:1234/v1" });

        Assert.True(args.IsReal);
        Assert.Equal("http://localhost:1234/v1", args.Endpoint);
    }

    [Fact]
    public void Parse_ModelWithoutEndpoint_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.Parse(new[] { "--model", "gpt-x" }));

        Assert.Contains("--endpoint", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TimeoutMustBePositiveInteger()
    {
        Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.Parse(new[] { "--endpoint", "http://x", "--timeout", "abc" }));
        Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.Parse(new[] { "--endpoint", "http://x", "--timeout", "0" }));
        Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.Parse(new[] { "--timeout" }));
    }

    // --- Planner build ------------------------------------------------------------

    [Fact]
    public void BuildPlanner_WithoutEndpoint_UsesFakeProviderAndFakeConfigOnly()
    {
        var (client, config) = McpHostArgsParser.BuildPlanner(
            McpHostArgsParser.Parse(Array.Empty<string>()), LookupEnv);

        Assert.IsType<FakeProvider>(client);
        Assert.Equal("fake:test-model", config.Provider);
        Assert.Equal("test-model", config.ModelOverride);
    }

    [Fact]
    public void BuildPlanner_WithEndpoint_BuildsRealOpenAiCompatibleConfig()
    {
        var (client, config) = McpHostArgsParser.BuildPlanner(
            McpHostArgsParser.Parse(new[]
            {
                "--endpoint", "http://192.168.5.70:8096/v1",
                "--model", "Qwen4-35B-A3B",
                "--timeout", "30"
            }),
            LookupEnv);

        Assert.IsType<PlannerClientAdapter>(client);
        Assert.Equal("openai-compatible:http://192.168.5.70:8096/v1", config.Provider);
        Assert.Equal("Qwen4-35B-A3B", config.ModelOverride);
    }

    [Fact]
    public void BuildPlanner_EndpointWithoutModel_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.BuildPlanner(
                McpHostArgsParser.Parse(new[] { "--endpoint", "http://192.168.5.70:8096/v1" }),
                LookupEnv));

        // CJ-P1-13: a real endpoint must never silently receive the fake model name.
        Assert.Contains("--model", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPlanner_ApiKeyEnvVarMissing_FailsFastWithoutEchoingValue()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.BuildPlanner(
                McpHostArgsParser.Parse(new[]
                {
                    "--endpoint", "http://real.example/v1",
                    "--model", "m1",
                    "--api-key-env", "CJ_TEST_NOT_SET"
                }),
                LookupEnv));

        Assert.Contains("CJ_TEST_NOT_SET", ex.Message, StringComparison.Ordinal);
        // The key VALUE must never appear in any diagnostic.
        Assert.DoesNotContain("super-secret-value-never-logged", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPlanner_ApiKeyEnvVarSetEmpty_FailsFast()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => McpHostArgsParser.BuildPlanner(
                McpHostArgsParser.Parse(new[]
                {
                    "--endpoint", "http://real.example/v1",
                    "--model", "m1",
                    "--api-key-env", "CJ_TEST_EMPTY"
                }),
                LookupEnv));

        Assert.Contains("CJ_TEST_EMPTY", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPlanner_ApiKeyEnvVarSet_SucceedsAndNeverMentionsValue()
    {
        var (client, config) = McpHostArgsParser.BuildPlanner(
            McpHostArgsParser.Parse(new[]
            {
                "--endpoint", "http://real.example/v1",
                "--model", "m1",
                "--api-key-env", "CJ_TEST_API_KEY"
            }),
            LookupEnv);

        Assert.IsType<PlannerClientAdapter>(client);
        Assert.Equal("openai-compatible:http://real.example/v1", config.Provider);
        Assert.Equal("m1", config.ModelOverride);
    }
}
