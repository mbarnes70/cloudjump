/// <summary>
/// Interface for capture policy decisions (private-mode exclusion).
/// Phase 1 ships a permissive default + an exclude-list check skeleton.
/// Real exclusion enforcement (window compositing etc.) is Phase 2.
/// </summary>
namespace CloudJump.Capture;

/// <summary>Return true to allow capture of the given process.</summary>
public delegate bool CapturePolicyEvaluator(string processName);

/// <summary>
/// Policy for deciding whether to capture a window/process in private mode.
/// Phase 1: permissive default + exclude-list check skeleton.
/// </summary>
public interface ICapturePolicy
{
    /// <summary>Returns true if the frame for the given process should be captured.</summary>
    /// <param name="processName">Name of the process (e.g. "notepad", "WindowsTerminal").</param>
    bool ShouldCapture(string processName);
}

/// <summary>
/// Permissive default implementation: always allows capture.
/// Phase 2 will replace this with proper exclusion enforcement.
/// </summary>
public class PermissiveCapturePolicy : ICapturePolicy
{
    /// <inheritdoc />
    public bool ShouldCapture(string processName) => true;
}

/// <summary>
/// Exclude-list implementation: captures everything except processes in the exclude list.
/// </summary>
public class ExcludeListCapturePolicy : ICapturePolicy
{
    private readonly HashSet<string> _excludeList;

    /// <summary>Constructs an exclude-list policy.</summary>
    /// <param name="excludeList">Process names to exclude from capture.</param>
    public ExcludeListCapturePolicy(IEnumerable<string> excludeList)
    {
        _excludeList = new HashSet<string>(excludeList, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public bool ShouldCapture(string processName) => !_excludeList.Contains(processName);
}