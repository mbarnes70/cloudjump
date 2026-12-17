using System;

namespace CloudJump.Brain.Transport;

/// <summary>
/// Minimal logging seam for the WebSocket transport.
/// TODO(orchestrator): when CloudJump.Brain.csproj gains a reference to CloudJump.Core,
/// replace with Core's ILoggerFactory / LogSetup.CreateProductionDefault().
/// </summary>
public interface ITransportLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? ex = null);
}

/// <summary>
/// Null logger — does nothing. Used when no logger is injected.
/// </summary>
public sealed class NullTransportLog : ITransportLog
{
    public static readonly NullTransportLog Instance = new();

    private NullTransportLog() { }

    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? ex = null) { }
}

/// <summary>
/// Simple console logger for local development.
/// </summary>
public sealed class ConsoleTransportLog : ITransportLog
{
    public void Info(string message) => Console.WriteLine($"[INFO] {DateTime.UtcNow:O} {message}");

    public void Warn(string message) => Console.WriteLine($"[WARN] {DateTime.UtcNow:O} {message}");

    public void Error(string message, Exception? ex = null)
    {
        Console.WriteLine($"[ERROR] {DateTime.UtcNow:O} {message}");
        if (ex != null) Console.WriteLine(ex);
    }
}