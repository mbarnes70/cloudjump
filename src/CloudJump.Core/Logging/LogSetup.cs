using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudJump.Core.Logging;

/// <summary>
/// Builds an <see cref="ILoggerFactory"/> with two sinks:
///  - a console provider, and
///  - a rolling daily-file provider that writes plain-text log files under an
///    injectable base directory (production default: %LOCALAPPDATA%\CloudJump\logs).
///
/// No third-party rolling-file package is needed; the daily roll is a small
/// custom <see cref="ILoggerProvider"/>.
/// </summary>
public static class LogSetup
{
    /// <summary>
    /// Creates the production-default logger factory (console + daily files under
    /// %LOCALAPPDATA%\CloudJump\logs).
    /// </summary>
    public static ILoggerFactory CreateProductionDefault(LogLevel minLevel = LogLevel.Information)
    {
        string localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string logDir = Path.Combine(localAppData, "CloudJump", "logs");
        return Create(logDir, minLevel);
    }

    /// <summary>
    /// Creates a logger factory writing to the console and to daily-rolled files
    /// under <paramref name="logDirectory"/>. The directory is created on demand.
    /// </summary>
    public static ILoggerFactory Create(string logDirectory, LogLevel minLevel = LogLevel.Information)
    {
        return new LoggerFactory(
        [
            new SimpleConsoleLoggerProvider(),
            new DailyFileLoggerProvider(logDirectory, minLevel),
        ]);
    }
}

/// <summary>
/// Minimal console logger provider that formats a plain, timestamped line.
/// (Microsoft's ConsoleLoggerProvider would also work, but this keeps the
/// format explicit and dependency-light.)
/// </summary>
public sealed class SimpleConsoleLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new SimpleConsoleLogger(categoryName);
    public void Dispose()
    {
        // Nothing to release.
    }

    private sealed class SimpleConsoleLogger : ILogger
    {
        private readonly string _category;

        public SimpleConsoleLogger(string category)
        {
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            // Scopes are ignored by this simple provider.
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // Redact any secrets in the message and exception before printing to console.
            string safeMessage = Redaction.Sanitize(formatter(state, exception));
            string safeExceptionDetail = exception is null
                ? string.Empty
                : $"\n  {Redaction.Sanitize(exception.ToString())}";
            string line =
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{logLevel.ToString().ToUpperInvariant()}]" +
                $" [{_category}] {safeMessage}" +
                safeExceptionDetail;
            Console.WriteLine(line);
        }
    }
}
