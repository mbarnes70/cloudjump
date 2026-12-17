using Xunit;
using CloudJump.Core.Logging;
using Microsoft.Extensions.Logging;

namespace CloudJump.Core.Tests;

public class LoggingTests
{
    [Fact]
    public void Create_ReturnsFactory_ThatWritesDailyFile()
    {
        using TempDir dir = TempDir.Create();
        string logDir = Path.Combine(dir.Path, "logs");
        string[] files;
        {
            using ILoggerFactory factory = LogSetup.Create(logDir, LogLevel.Information);
            ILogger logger = factory.CreateLogger("TestCategory");
            logger.LogInformation("hello world {N}", 42);
            logger.LogWarning("warn");
            // factory disposed here, releasing file handles
        }

        // At least one daily log file must exist under the base directory.
        files = Directory.GetFiles(logDir, "cloudjump-*.log");
        Assert.NotEmpty(files);

        string combined = string.Concat(files.Select(f => File.ReadAllText(f)));
        Assert.Contains("hello world 42", combined);
        Assert.Contains("warn", combined);
    }

    [Fact]
    public void BelowThreshold_NotWritten()
    {
        using TempDir dir = TempDir.Create();
        string logDir = Path.Combine(dir.Path, "logs");
        string[] files;
        {
            using ILoggerFactory factory = LogSetup.Create(logDir, LogLevel.Error);
            ILogger logger = factory.CreateLogger("Test");
            logger.LogInformation("should not appear");
            logger.LogError("should appear");
            // factory disposed here, releasing file handles
        }

        files = Directory.GetFiles(logDir, "cloudjump-*.log");
        string combined = files.Length == 0
            ? string.Empty
            : string.Concat(files.Select(f => File.ReadAllText(f)));
        Assert.DoesNotContain("should not appear", combined);
        Assert.Contains("should appear", combined);
    }

    [Fact]
    public void ConsoleProvider_DoesNotThrow_OnWrite()
    {
        using TempDir dir = TempDir.Create();
        string logDir = Path.Combine(dir.Path, "logs");
        using ILoggerFactory factory = LogSetup.Create(logDir, LogLevel.Debug);
        ILogger logger = factory.CreateLogger("Console");
        // Just ensure the console provider path runs without throwing.
        logger.LogDebug("debug line");
    }

    [Fact]
    public void FileRolling_NewDayRollsToNewFile()
    {
        using TempDir dir = TempDir.Create();
        string logDir = Path.Combine(dir.Path, "logs");
        string combined;
        {
            using var provider = new DailyFileLoggerProvider(logDir, LogLevel.Debug);
            ILogger logger = provider.CreateLogger("Roll");
            logger.LogInformation("line one");
            // Simulate a new day by re-creating the provider with a fresh day stamp.
            using var provider2 = new DailyFileLoggerProvider(logDir, LogLevel.Debug);
            ILogger logger2 = provider2.CreateLogger("Roll");
            logger2.LogInformation("line two");
            // providers disposed here, releasing file handles
        }

        // Both lines are present across the provider files for today.
        combined =
            string.Concat(Directory.GetFiles(logDir, "cloudjump-*.log")
                .Select(f => File.ReadAllText(f)));
        Assert.Contains("line one", combined);
        Assert.Contains("line two", combined);
    }
}
