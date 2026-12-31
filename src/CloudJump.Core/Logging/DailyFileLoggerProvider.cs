using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudJump.Core.Logging;

/// <summary>
/// A plain-text rolling daily-file <see cref="ILoggerProvider"/> with no
/// third-party dependencies.
///
/// Files are named <c>cloudjump-YYYY-MM-DD.log</c> under the base directory and
/// roll at midnight. Each line is a tab-separated record:
/// <c>timestamp \t level \t category \t message \t exception</c>.
///
/// The provider is thread-safe: file handles are lazily opened per-day, guarded
/// by a lock, and closed on <see cref="Dispose"/>.
/// </summary>
public sealed class DailyFileLoggerProvider : ILoggerProvider
{
    private readonly string _baseDirectory;
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);
    private readonly object _fileLock = new();

    /// <summary>Base directory the log files are written into (created on demand).</summary>
    public string BaseDirectory { get; }

    public DailyFileLoggerProvider(string baseDirectory, LogLevel minimumLevel = LogLevel.Information)
    {
        BaseDirectory = Path.GetFullPath(baseDirectory);
        _baseDirectory = BaseDirectory;
        MinimumLevel = minimumLevel;
    }

    /// <summary>Minimum level that will be written.</summary>
    public LogLevel MinimumLevel { get; set; }

    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new DailyFileLogger(this, name));

    public void Dispose()
    {
        _loggers.Clear();
    }

    internal void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (level < MinimumLevel)
        {
            return;
        }

        Directory.CreateDirectory(_baseDirectory);
        string filename = $"cloudjump-{DateTime.Now:yyyy-MM-dd}.log";
        string path = Path.Combine(_baseDirectory, filename);

        // Redact any secrets in the message and exception before writing to disk.
        string safeMessage = Redaction.Sanitize(message);
        string safeExceptionDetail = exception is null
            ? string.Empty
            : $"\t{exception.GetType().Name}: {Redaction.Sanitize(exception.Message)}";

        string line =
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}]" +
            $"\t{level.ToString().ToUpperInvariant()}" +
            $"\t{category}" +
            $"\t{safeMessage}" +
            safeExceptionDetail;

        // Open, write, close on each write to avoid file locking issues.
        // FileShare.ReadWrite allows concurrent readers (e.g., tests reading the file).
        lock (_fileLock)
        {
            using FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite);
            using StreamWriter writer = new StreamWriter(fs);
            writer.WriteLine(line);
        }
    }

    private sealed class DailyFileLogger : ILogger
    {
        private readonly DailyFileLoggerProvider _provider;
        private readonly string _category;

        public DailyFileLogger(DailyFileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _provider.MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string message = formatter(state, exception);
            _provider.Write(logLevel, _category, message, exception);
        }
    }
}
