using System.Runtime.InteropServices;

namespace CloudJump.Uia;

/// <summary>
/// The one consistent failure type of the UIA layer. Wraps low-level COM
/// faults (a stale or vanished element handle raising <see cref="COMException"/>)
/// so callers of the exporter and adapter see a single exception type, with
/// the original exception preserved as <see cref="Exception.InnerException"/>.
/// Introduced by P2-36R to close the two raw-exception escapes documented in
/// P2-30 (UiaFaultInjectionTests).
/// </summary>
public sealed class UiaException : Exception
{
    /// <param name="message">Human-readable description of the failed UIA operation.</param>
    public UiaException(string message) : base(message) { }

    /// <param name="message">Human-readable description of the failed UIA operation.</param>
    /// <param name="innerException">The original low-level failure (e.g. <see cref="COMException"/>).</param>
    public UiaException(string message, Exception innerException) : base(message, innerException) { }
}
