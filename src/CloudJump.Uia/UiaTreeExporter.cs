using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace CloudJump.Uia;

/// <summary>
/// Core tree walking and export logic — purely read-only, interface-driven for testability.
/// </summary>
public sealed class UiaTreeExporter
{
    private readonly IUIAutomationAdapter _adapter;

    public UiaTreeExporter(IUIAutomationAdapter adapter)
    {
        _adapter = adapter;
    }

    /// <summary>
    /// Walks the control-view subtree of the given root element and exports nodes.
    /// A stale or vanished UIA handle (COM fault during the walk) surfaces as
    /// <see cref="UiaException"/> with the original <see cref="COMException"/>
    /// preserved as <see cref="Exception.InnerException"/> — never raw.
    /// </summary>
    /// <param name="root">The root UIA element to start from.</param>
    /// <param name="options">Walk configuration (caps, offscreen inclusion).</param>
    /// <returns>Export result with formatted text and metadata.</returns>
    public UiaExportResult Export(IUIElement root, UiaTreeWalkOptions? options = null)
    {
        options ??= new UiaTreeWalkOptions();

        var nodes = new List<UiaNode>();
        var visited = new HashSet<object>(); // prevent cycles via native handle
        int truncatedCount = 0;

        try
        {
            Walk(root, 0, nodes, visited, options, ref truncatedCount);
        }
        catch (COMException com)
        {
            // P2-36R (closes the P2-30 escape finding): a stale/vanished element
            // handle raises COMException mid-walk. Wrap it so every caller sees
            // the one consistent UIA failure type with the cause preserved.
            throw new UiaException(
                $"UIA tree export failed: {com.Message} (HResult 0x{com.HResult:X8})", com);
        }

        var exportText = FormatExport(nodes, truncatedCount);
        return new UiaExportResult
        {
            ExportText = exportText,
            TotalNodes = nodes.Count,
            WasTruncated = truncatedCount > 0
        };
    }

    /// <summary>
    /// Validates that the element at the given index still matches (runtime ID + bounds).
    /// This is the pre-action re-validation check from DESIGN.md §6.2.
    /// </summary>
    /// <param name="nodes">The nodes from the most recent export.</param>
    /// <param name="index">1-based index to validate (matches #N in export).</param>
    /// <param name="currentRoot">Current root element (window may have changed).</param>
    /// <returns>Validation result (Valid or Refused with reason).</returns>
    public ValidationResult Validate(IReadOnlyList<UiaNode> nodes, int index, IUIElement currentRoot)
    {
        if (index < 1 || index > nodes.Count)
        {
            return ValidationResult.Refused($"Index #{index} out of range (1-{nodes.Count})");
        }

        var expectedNode = nodes[index - 1];

        // Re-find the element by runtime ID from the current tree
        var currentElement = FindElementByRuntimeId(currentRoot, RuntimeIdToArray(expectedNode.RuntimeId));
        if (currentElement == null)
        {
            return ValidationResult.Refused($"Element #{index} no longer exists at runtime ID {expectedNode.RuntimeId}");
        }

        // Check runtime ID matches
        var currentRuntimeId = _adapter.GetRuntimeIdAsLong(currentElement);
        if (currentRuntimeId != expectedNode.RuntimeId)
        {
            return ValidationResult.Refused($"Element #{index} runtime ID changed (was {expectedNode.RuntimeId}, now {currentRuntimeId})");
        }

        // Check bounding rectangle matches
        var currentBounds = _adapter.GetBoundingRectangle(currentElement);
        if (currentBounds != expectedNode.Bounds)
        {
            return ValidationResult.Refused($"Element #{index} bounds changed (was {expectedNode.Bounds}, now {currentBounds})");
        }

        // Check password exclusion still holds (defense in depth)
        if (_adapter.IsPasswordElement(currentElement))
        {
            return ValidationResult.Refused($"Element #{index} is now a password element");
        }

        return ValidationResult.Valid(expectedNode);
    }

    /// <summary>
    /// Walks the tree depth-first, applying filters and caps.
    /// </summary>
    private void Walk(
        IUIElement element,
        int depth,
        List<UiaNode> nodes,
        HashSet<object> visited,
        UiaTreeWalkOptions options,
        ref int truncatedCount)
    {
        // Prevent cycles
        var handle = element.NativeHandle;
        if (!visited.Add(handle))
        {
            return; // already visited
        }

        // Password exclusion — MUST happen before index assignment
        if (_adapter.IsPasswordElement(element))
        {
            return; // skip this element AND its children entirely
        }

        // Skip offscreen elements unless requested
        if (!options.IncludeOffscreen && _adapter.IsOffscreen(element))
        {
            return;
        }

        // Check depth cap
        if (depth > options.MaxDepth)
        {
            truncatedCount++;
            return;
        }

        // Check node cap
        if (nodes.Count >= options.MaxNodes)
        {
            truncatedCount++;
            return;
        }

        // Create node
        var node = new UiaNode
        {
            Index = nodes.Count + 1, // 1-based, assigned after filtering
            Role = _adapter.GetControlTypeName(element),
            Name = _adapter.GetName(element),
            AutomationId = _adapter.GetAutomationId(element),
            RuntimeId = _adapter.GetRuntimeIdAsLong(element),
            Bounds = _adapter.GetBoundingRectangle(element),
            IsInteractive = _adapter.HasInteractivePatterns(element)
        };

        nodes.Add(node);

        // Recurse to children
        var children = _adapter.GetChildren(element);
        int childIndex = 0;
        foreach (var child in children)
        {
            Walk(child, depth + 1, nodes, visited, options, ref truncatedCount);
            childIndex++;
            
            // Check caps after each child returns
            if (nodes.Count >= options.MaxNodes)
            {
                // Count remaining children as truncated
                var remainingChildren = children.Count - childIndex;
                if (remainingChildren > 0)
                    truncatedCount += remainingChildren;
                break;
            }
        }
    }

    /// <summary>
    /// Formats the nodes into the export string format:
    /// Header: "UIA Tree Export: N elements" (+ " [TRUNCATED]" if capped)
    /// Each element: "#N <role> "<name>" [id=<AutomationId>] at <x>,<y> <w>x<h>
    /// </summary>
    private string FormatExport(List<UiaNode> nodes, int truncatedCount)
    {
        var sb = new StringBuilder();

        // Header
        sb.AppendLine($"UIA Tree Export: {nodes.Count} elements{(truncatedCount > 0 ? " [TRUNCATED]" : "")}");

        // Elements
        foreach (var node in nodes)
        {
            var line = $"#{node.Index} {node.Role} \"{EscapeName(node.Name)}\"";
            
            if (!string.IsNullOrEmpty(node.AutomationId))
            {
                line += $" [id={node.AutomationId}]";
            }
            
            line += $" at {node.Bounds.X},{node.Bounds.Y} {node.Bounds.Width}x{node.Bounds.Height}";
            
            sb.AppendLine(line);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Escapes quotes and backslashes in element names for the export format.
    /// </summary>
    private static string EscapeName(string name)
    {
        return name.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    /// <summary>
    /// Converts a combined long runtime ID back to int array for lookup.
    /// </summary>
    private static int[] RuntimeIdToArray(long runtimeId)
    {
        // RuntimeId is stored as: (long)id[0] << 32 | (uint)id[1] | ... 
        // For simplicity, we store the first int as the primary identifier
        // Real implementation would need full array reconstruction
        return new[] { (int)(runtimeId >> 32), (int)(runtimeId & 0xFFFFFFFF) };
    }

    /// <summary>
    /// Recursively finds an element by runtime ID starting from root.
    /// </summary>
    private IUIElement? FindElementByRuntimeId(IUIElement root, int[] runtimeId)
    {
        // Check root itself first
        var rootRuntimeId = _adapter.GetRuntimeIdAsLong(root);
        var rootIdArray = RuntimeIdToArray(rootRuntimeId);
        if (ArraysEqual(rootIdArray, runtimeId))
        {
            return root;
        }

        // Recurse into children
        foreach (var child in _adapter.GetChildren(root))
        {
            var found = FindElementByRuntimeId(child, runtimeId);
            if (found != null)
                return found;
        }

        return null;
    }

    private static bool ArraysEqual(int[] a, int[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}