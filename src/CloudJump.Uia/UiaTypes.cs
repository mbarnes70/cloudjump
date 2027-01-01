using System.Drawing;
using System.Runtime.InteropServices;

namespace CloudJump.Uia;

/// <summary>
/// Seam for UIA operations — allows full unit testing with a fake adapter.
/// Real implementation wraps UIAutomationClient COM; fake implementation uses in-memory trees.
/// </summary>
public interface IUIAutomationAdapter
{
    /// <summary>
    /// Gets the root element for a given window handle.
    /// </summary>
    IUIElement? GetRootElement(IntPtr windowHandle);

    /// <summary>
    /// Gets the element from a runtime ID.
    /// </summary>
    IUIElement? GetElementByRuntimeId(int[] runtimeId);

    /// <summary>
    /// Checks if an element matches the IsPassword property.
    /// </summary>
    bool IsPasswordElement(IUIElement element);

    /// <summary>
    /// Gets the bounding rectangle of an element in physical screen pixels.
    /// </summary>
    Rectangle GetBoundingRectangle(IUIElement element);

    /// <summary>
    /// Gets the control type name (e.g., "Button", "Edit", "Window").
    /// </summary>
    string GetControlTypeName(IUIElement element);

    /// <summary>
    /// Gets the element's Name property.
    /// </summary>
    string GetName(IUIElement element);

    /// <summary>
    /// Gets the element's AutomationId property.
    /// </summary>
    string GetAutomationId(IUIElement element);

    /// <summary>
    /// Gets the element's RuntimeId as a long (combined from the int array).
    /// FIX CJ-P0-4: this is now a stable 64-bit hash of the FULL runtime ID
    /// (not a truncation to the first two ints), so elements in the same
    /// process/HWND no longer collide.
    /// </summary>
    long GetRuntimeIdAsLong(IUIElement element);

    /// <summary>
    /// FIX CJ-P0-4: Gets the FULL runtime ID of an element as an int array.
    /// UIA runtime IDs are variable-length ([42, hwnd], [42, hwnd, 4, childId],
    /// [7, pid, ...] for XAML/WPF); consumers must keep and compare the whole
    /// array, never a 2-int truncation.
    /// </summary>
    int[] GetFullRuntimeId(IUIElement element);

    /// <summary>
    /// Checks if the element is off-screen.
    /// </summary>
    bool IsOffscreen(IUIElement element);

    /// <summary>
    /// Checks if the element has interactive patterns (Invoke, ExpandCollapse, Toggle, Value, etc.).
    /// </summary>
    bool HasInteractivePatterns(IUIElement element);

    /// <summary>
    /// Gets the children of an element (control view).
    /// </summary>
    IReadOnlyList<IUIElement> GetChildren(IUIElement element);

    /// <summary>
    /// Tries to get the ValuePattern value - throws if called on password element.
    /// </summary>
    string? TryGetValue(IUIElement element);
}

/// <summary>
/// Opaque handle to a UIA element — the real implementation wraps IUIAutomationElement.
/// </summary>
public interface IUIElement
{
    /// <summary>
    /// Unique identifier for debugging/comparison.
    /// </summary>
    object NativeHandle { get; }
}

/// <summary>
/// Configuration for tree walking.
/// </summary>
public sealed class UiaTreeWalkOptions
{
    /// <summary>
    /// Maximum number of nodes to include in the export (default: 500).
    /// </summary>
    public int MaxNodes { get; init; } = 500;

    /// <summary>
    /// Maximum depth to traverse (default: 12).
    /// </summary>
    public int MaxDepth { get; init; } = 12;

    /// <summary>
    /// Whether to include offscreen elements (default: false).
    /// </summary>
    public bool IncludeOffscreen { get; init; } = false;
}

/// <summary>
/// Represents a single node in the exported UIA tree.
/// </summary>
public sealed class UiaNode
{
    /// <summary>
    /// 1-based index assigned during export (stable within one export).
    /// </summary>
    public int Index { get; init; }

    /// <summary>
    /// Control type name (e.g., "Button", "Edit", "Window").
    /// </summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>
    /// Element's Name property.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Element's AutomationId property.
    /// </summary>
    public string AutomationId { get; init; } = string.Empty;

    /// <summary>
    /// FIX CJ-P0-4: The FULL UIA runtime ID (variable length). This is the
    /// authoritative element identity; <see cref="RuntimeId"/> is only a
    /// derived 64-bit hash kept for wire-format compatibility.
    /// </summary>
    public int[] RuntimeIdFull { get; init; } = Array.Empty<int>();

    /// <summary>
    /// 64-bit hash of the full runtime ID (stable composite key).
    /// Kept for backward compatibility with the export/wire format; identity
    /// comparisons must use <see cref="RuntimeIdFull"/>.
    /// </summary>
    public long RuntimeId { get; init; }

    /// <summary>
    /// Bounding rectangle in physical screen pixels.
    /// </summary>
    public Rectangle Bounds { get; init; }

    /// <summary>
    /// Whether the element has interactive patterns (Invoke, ExpandCollapse, Toggle, Value, etc.).
    /// </summary>
    public bool IsInteractive { get; init; }
}

/// <summary>
/// Result of the FormatExport operation.
/// </summary>
public sealed class UiaExportResult
{
    /// <summary>
    /// The formatted export string (one line per element, plus header/truncation marker).
    /// </summary>
    public string ExportText { get; init; } = string.Empty;

    /// <summary>
    /// Total number of nodes that would have been exported (before truncation).
    /// </summary>
    public int TotalNodes { get; init; }

    /// <summary>
    /// Whether the export was truncated due to max nodes/depth.
    /// </summary>
    public bool WasTruncated { get; init; }
}

/// <summary>
/// Result of validating a node at a specific index.
/// </summary>
public sealed class ValidationResult
{
    /// <summary>
    /// Whether the validation passed (element still exists with same runtime ID and bounds).
    /// </summary>
    public bool IsValid { get; init; }

    /// <summary>
    /// Human-readable reason if validation failed.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// The node that was validated (may be null if not found).
    /// </summary>
    public UiaNode? ValidatedNode { get; init; }

    public static ValidationResult Valid(UiaNode node) => new() { IsValid = true, ValidatedNode = node };

    public static ValidationResult Refused(string reason) => new() { IsValid = false, Reason = reason };
}