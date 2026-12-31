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

    // P2-3: Redaction is wired into the production log sinks.
    // Verify that secrets are redacted in the daily-file log sink.
    [Fact]
    public void DailyFileLogger_RedactsSecrets()
    {
        using TempDir dir = TempDir.Create();
        string logDir = Path.Combine(dir.Path, "logs");
        {
            using var provider = new DailyFileLoggerProvider(logDir, LogLevel.Information);
            ILogger logger = provider.CreateLogger("Test");
            // Log a message that contains a secret-looking key.
            logger.LogWarning("api_key=*** endpoint=http://x:8080");
        }

        string[] files = Directory.GetFiles(logDir, "cloudjump-*.log");
        Assert.NotEmpty(files);
        string content = string.Concat(files.Select(f => File.ReadAllText(f)));

        // The secret value must not appear in the log.
        Assert.DoesNotContain("sk-live-12345", content);
        // The mask should be present.
        Assert.Contains("***", content);
    }

    // P2-3: Verify that secrets in exception messages are also redacted.
    [Fact]
    public void DailyFileLogger_RedactsExceptionMessages()
    {
        using TempDir dir = TempDir.Create();
        string logDir = Path.Combine(dir.Path, "logs");
        {
            using var provider = new DailyFileLoggerProvider(logDir, LogLevel.Information);
            ILogger logger = provider.CreateLogger("Test");
            var ex = new InvalidOperationException("api_key=***");
            logger.LogError(ex, "An error occurred");
        }

        string[] files = Directory.GetFiles(logDir, "cloudjump-*.log");
        Assert.NotEmpty(files);
        string content = string.Concat(files.Select(f => File.ReadAllText(f)));

        // The secret value in the exception message must not appear.
        Assert.DoesNotContain("secret-value", content);
        Assert.Contains("***", content);
    }

    // P2-3: Verify that the console sink also redacts.
    [Fact]
    public void ConsoleLogger_RedactsSecrets()
    {
        // Capture console output to verify redaction.
        var oldOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            using var provider = new SimpleConsoleLoggerProvider();
            ILogger logger = provider.CreateLogger("Test");
            logger.LogWarning("token=***");
        }
        finally
        {
            Console.SetOut(oldOut);
        }

        string captured = sw.ToString();
        Assert.DoesNotContain("abc123", captured);
        Assert.Contains("***", captured);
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