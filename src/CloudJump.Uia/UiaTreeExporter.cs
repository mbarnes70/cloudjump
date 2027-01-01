using System.Collections.Generic;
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
    /// Walks the tree depth-first, applying filters and caps.
    /// A stale or vanished UIA handle (COM fault during the walk) surfaces as
    /// <see cref="UiaException"/> with the original <see cref="COMException"/>
    /// preserved as <see cref="Exception.InnerException"/> — never raw.
    /// </summary>
    /// <param name="root">The root UIA element to start from.</param>
    /// <param name="options">Walk configuration (caps, offscreen inclusion).</param>
    /// <returns>Export result with formatted text and metadata.</returns>
    public UiaExportResult Export(IUIElement root, UiaTreeWalkOptions? options = null)
    {
        var (nodes, truncatedCount) = ExportNodesWithCount(root, options);

        var exportText = FormatExport(nodes, truncatedCount);
        return new UiaExportResult
        {
            ExportText = exportText,
            TotalNodes = nodes.Count,
            WasTruncated = truncatedCount > 0
        };
    }

    /// <summary>
    /// FIX CJ-P1-5: the unified snapshot path — exports the tree ONCE and
    /// returns the full <see cref="UiaNode"/> list (with FULL runtime IDs,
    /// CJ-P0-4) so callers can cache one snapshot per action-batch and render
    /// from it. Consumers must act against THIS list, not a re-export.
    /// A stale or vanished UIA handle surfaces as <see cref="UiaException"/>.
    /// </summary>
    public IReadOnlyList<UiaNode> ExportNodes(IUIElement root, UiaTreeWalkOptions? options = null)
    {
        return ExportNodesWithCount(root, options).Nodes;
    }

    private (List<UiaNode> Nodes, int TruncatedCount) ExportNodesWithCount(
        IUIElement root, UiaTreeWalkOptions? options)
    {
        options ??= new UiaTreeWalkOptions();

        var nodes = new List<UiaNode>();
        var visited = new HashSet<object>(); // prevent cycles via full-runtime-ID key
        int truncatedCount = 0;

        try
        {
            Walk(root, 0, nodes, visited, options, ref truncatedCount);
        }
        catch (System.Runtime.InteropServices.COMException com)
        {
            // P2-36R (closes the P2-30 escape finding): a stale/vanished element
            // handle raises COMException mid-walk. Wrap it so every caller sees
            // the one consistent UIA failure type with the cause preserved.
            throw new UiaException(
                $"UIA tree export failed: {com.Message} (HResult 0x{com.HResult:X8})", com);
        }

        return (nodes, truncatedCount);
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

        // FIX CJ-P0-4: compare the FULL runtime ID array, not a 2-int truncation.
        int[] expectedRuntimeId = expectedNode.RuntimeIdFull is { Length: > 0 } full
            ? full
            : RuntimeIdToArray(expectedNode.RuntimeId); // legacy nodes without the full array

        // Re-find the element by runtime ID from the current tree
        var currentElement = FindElementByRuntimeId(currentRoot, expectedRuntimeId);
        if (currentElement == null)
        {
            return ValidationResult.Refused($"Element #{index} no longer exists at runtime ID {expectedNode.RuntimeId}");
        }

        // Check runtime ID matches
        if (expectedNode.RuntimeIdFull is { Length: > 0 })
        {
            int[] currentFull;
            try { currentFull = _adapter.GetFullRuntimeId(currentElement); }
            catch { currentFull = Array.Empty<int>(); }

            if (!RuntimeIdsEqual(currentFull, expectedNode.RuntimeIdFull))
            {
                return ValidationResult.Refused($"Element #{index} runtime ID changed");
            }
        }
        else
        {
            // Legacy path: nodes created before the full runtime ID was stored.
            var currentRuntimeId = _adapter.GetRuntimeIdAsLong(currentElement);
            if (currentRuntimeId != expectedNode.RuntimeId)
            {
                return ValidationResult.Refused($"Element #{index} runtime ID changed (was {expectedNode.RuntimeId}, now {currentRuntimeId})");
            }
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
    /// FIX P2-2: Failed runtime-ID lookups return a unique sentinel, not 0,
    /// to prevent silent de-duplication loss.
    /// FIX P2-3: Offscreen elements are skipped (node not added), but children are
    /// still recursed into — partially-visible containers may have on-screen descendants.
    /// </summary>
    private void Walk(
        IUIElement element,
        int depth,
        List<UiaNode> nodes,
        HashSet<object> visited,
        UiaTreeWalkOptions options,
        ref int truncatedCount)
    {
        // Prevent cycles via native handle (runtime ID)
        var handle = element.NativeHandle;
        if (!visited.Add(handle))
        {
            return; // already visited
        }

        // Password exclusion — MUST happen before index assignment.
        // Password elements and their ENTIRE subtree are excluded (intentional security).
        if (_adapter.IsPasswordElement(element))
        {
            return; // skip this element AND its children entirely
        }

        // Check if offscreen - FIX P2-3: skip node but still recurse into children
        // A partially-visible container may have on-screen descendants that need to be exported.
        bool skipNode = !options.IncludeOffscreen && _adapter.IsOffscreen(element);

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

        // Create node only if not skipped (offscreen or below caps)
        if (!skipNode)
        {
            var node = new UiaNode
            {
                Index = nodes.Count + 1, // 1-based, assigned after filtering
                Role = _adapter.GetControlTypeName(element),
                Name = _adapter.GetName(element),
                AutomationId = _adapter.GetAutomationId(element),
                // FIX CJ-P0-4: store the FULL runtime ID; the long is a derived hash.
                RuntimeIdFull = _adapter.GetFullRuntimeId(element),
                RuntimeId = _adapter.GetRuntimeIdAsLong(element),
                Bounds = _adapter.GetBoundingRectangle(element),
                IsInteractive = _adapter.HasInteractivePatterns(element)
            };
            nodes.Add(node);
        }

        // FIX P2-3: Always recurse into children for offscreen parents to capture
        // on-screen descendants that would otherwise be lost.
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
    /// FIX P2-5: Bounded to MaxRuntimeIdWalkNodes to match the adapter's bound.
    /// </summary>
    private IUIElement? FindElementByRuntimeId(IUIElement root, int[] runtimeId)
    {
        int visited = 0;
        var stack = new Stack<IUIElement>();
        stack.Push(root);

        while (stack.Count > 0 && visited < 20000) // P2-5: bound to 20,000 nodes like adapter
        {
            var current = stack.Pop();
            visited++;

            // FIX CJ-P0-4: compare FULL runtime ID arrays.
            int[] currentFull;
            try { currentFull = _adapter.GetFullRuntimeId(current); }
            catch { currentFull = Array.Empty<int>(); }

            if (RuntimeIdsEqual(currentFull, runtimeId))
            {
                return current;
            }

            foreach (var child in _adapter.GetChildren(current))
            {
                stack.Push(child);
            }
        }

        return null;
    }

    private static bool RuntimeIdsEqual(int[] a, int[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static bool RuntimeIdMatches(int[]? actual, int[] expected)
    {
        if (actual is null || actual.Length != expected.Length) return false;
        for (int i = 0; i < expected.Length; i++)
            if (actual[i] != expected[i]) return false;
        return true;
    }
}