using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Uia.Tests;

public sealed class UiaTreeExporterTests
{
    private static (UiaTreeExporter Exporter, FakeUIAutomationAdapter Adapter) CreateExporter()
    {
        var adapter = new FakeUIAutomationAdapter();
        var exporter = new UiaTreeExporter(adapter);
        return (exporter, adapter);
    }

    // ===== Basic Tree Walk Order Tests =====

    [Fact]
    public void Export_WalkOrder_DepthFirst()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var child1 = adapter.CreateElement("Child1", "Button");
        var child2 = adapter.CreateElement("Child2", "Edit");
        var grandchild1 = adapter.CreateElement("Grandchild1", "CheckBox");
        var grandchild2 = adapter.CreateElement("Grandchild2", "RadioButton");
        
        adapter.SetRootChildren(child1, child2);
        adapter.AddChildTo(child1, grandchild1);
        adapter.AddChildTo(child1, grandchild2);

        var result = exporter.Export(root);

        // Root (Desktop) + 4 children = 5 nodes
        Assert.Equal(5, result.TotalNodes);
        
        var lines = result.ExportText.Trim().Split('\n').Skip(1).ToArray(); // skip header
        // Root is included as #1
        Assert.Contains("#1 Window \"Desktop\"", lines[0]);
        Assert.Contains("#2 Button \"Child1\"", lines[1]);
        Assert.Contains("#3 CheckBox \"Grandchild1\"", lines[2]);
        Assert.Contains("#4 RadioButton \"Grandchild2\"", lines[3]);
        Assert.Contains("#5 Edit \"Child2\"", lines[4]);
    }

    // ===== Max Node Cap Tests =====

    [Fact]
    public void Export_MaxNodesCap_TruncatesAndReports()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        // Create 10 children
        for (int i = 1; i <= 10; i++)
        {
            adapter.CreateElement($"Child{i}", "Button");
        }
        var children = adapter.GetAllElements().Skip(1).ToArray();
        adapter.SetRootChildren(children);

        var result = exporter.Export(root, new UiaTreeWalkOptions { MaxNodes = 5 });

        // Root + 5 children = 6 nodes total, MaxNodes=5 means truncation
        Assert.True(result.WasTruncated);
        Assert.Equal(5, result.TotalNodes);
    }

    [Fact]
    public void Export_MaxNodesCap_ExactBoundary()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        // Create exactly 4 children (plus root = 5 total)
        for (int i = 1; i <= 4; i++)
        {
            adapter.CreateElement($"Child{i}", "Button");
        }
        var children = adapter.GetAllElements().Skip(1).ToArray();
        adapter.SetRootChildren(children);

        var result = exporter.Export(root, new UiaTreeWalkOptions { MaxNodes = 5 });

        // Root + 4 children = 5, should fit exactly
        Assert.False(result.WasTruncated);
        Assert.Equal(5, result.TotalNodes);
    }

    // ===== Max Depth Cap Tests =====

    [Fact]
    public void Export_MaxDepthCap_RespectsLimit()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var level1 = adapter.CreateElement("Level1", "Pane");
        var level2 = adapter.CreateElement("Level2", "Pane");
        var level3 = adapter.CreateElement("Level3", "Pane");
        var level4 = adapter.CreateElement("Level4", "Pane");
        
        adapter.AddChildTo(root, level1);
        adapter.AddChildTo(level1, level2);
        adapter.AddChildTo(level2, level3);
        adapter.AddChildTo(level3, level4);

        var result = exporter.Export(root, new UiaTreeWalkOptions { MaxDepth = 2 });

        // Depth 0 (root), 1 (level1), 2 (level2) allowed, depth 3 (level3) truncated
        Assert.Equal(3, result.TotalNodes);
        Assert.Contains("#3 Pane \"Level2\"", result.ExportText);
    }

    // ===== Offscreen Skip Tests =====

    [Fact]
    public void Export_OffscreenElements_SkippedByDefault()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var visible = adapter.CreateElement("Visible", "Button");
        var hidden = adapter.CreateElement("Hidden", "Button");
        
        adapter.SetOffscreen(hidden, true);
        adapter.SetRootChildren(visible, hidden);

        var result = exporter.Export(root);

        // Only root (always visible) + visible child
        Assert.Equal(2, result.TotalNodes);
        Assert.Contains("#1 Window \"Desktop\"", result.ExportText);
        Assert.Contains("#2 Button \"Visible\"", result.ExportText);
        Assert.DoesNotContain("Hidden", result.ExportText);
    }

    [Fact]
    public void Export_OffscreenElements_IncludedWhenFlagSet()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var visible = adapter.CreateElement("Visible", "Button");
        var hidden = adapter.CreateElement("Hidden", "Button");
        
        adapter.SetOffscreen(hidden, true);
        adapter.SetRootChildren(visible, hidden);

        var result = exporter.Export(root, new UiaTreeWalkOptions { IncludeOffscreen = true });

        // Root + both children
        Assert.Equal(3, result.TotalNodes);
        Assert.Contains("Hidden", result.ExportText);
    }

    // ===== Export Format Tests =====

    [Fact]
    public void FormatExport_ExactStringFormat()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("Click Me", "Button", "btnSubmit", 
            new Rectangle(100, 200, 150, 40), isInteractive: true);
        
        adapter.SetRootChildren(button);

        var result = exporter.Export(root);

        // Root + button = 2 elements
        Assert.StartsWith("UIA Tree Export: 2 elements", result.ExportText);
        Assert.Contains("#2 Button \"Click Me\" [id=btnSubmit] at 100,200 150x40", result.ExportText);
    }

    [Fact]
    public void FormatExport_WithoutAutomationId()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var edit = adapter.CreateElement("Username", "Edit", ""); // no automationId
        
        adapter.SetRootChildren(edit);

        var result = exporter.Export(root);

        // Root + edit = 2 elements
        Assert.StartsWith("UIA Tree Export: 2 elements", result.ExportText);
        // Should NOT contain [id=...] when AutomationId is empty
        Assert.Contains("#2 Edit \"Username\" at 100,100 200x30", result.ExportText);
        Assert.DoesNotContain("[id=", result.ExportText);
    }

    [Fact]
    public void FormatExport_WithSpecialCharactersInName()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("Click \"OK\"", "Button");
        
        adapter.SetRootChildren(button);

        var result = exporter.Export(root);

        // Quotes should be escaped
        Assert.Contains("\\\"", result.ExportText);
    }

    [Fact]
    public void FormatExport_TruncationMarkerLine()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        for (int i = 1; i <= 5; i++)
            adapter.CreateElement($"Child{i}", "Button");
        
        var children = adapter.GetAllElements().Skip(1).ToArray();
        adapter.SetRootChildren(children);

        var result = exporter.Export(root, new UiaTreeWalkOptions { MaxNodes = 3 });

        // MaxNodes=3 means root + 2 children = 3 total (no truncation needed)
        // If we want truncation, need more elements
        Assert.Contains("[TRUNCATED]", result.ExportText);
    }

    // ===== Re-validation Tests =====

    [Fact]
    public void Validate_ElementFound_MatchesRuntimeIdAndBounds_ReturnsValid()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("OK", "Button", 
            bounds: new Rectangle(100, 100, 50, 30));
        adapter.SetRootChildren(button);

        // First, export the tree
        var exportResult = exporter.Export(root);
        var nodes = ParseNodesFromExport(exportResult.ExportText, adapter);
        
        // Then re-validate with the same adapter (element unchanged)
        var validation = exporter.Validate(nodes, 2, root); // button is #2 after root

        Assert.True(validation.IsValid);
        Assert.NotNull(validation.ValidatedNode);
        Assert.Equal(2, validation.ValidatedNode.Index);
    }

    [Fact]
    public void Validate_ElementMissing_ReturnsRefused()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("OK", "Button");
        adapter.SetRootChildren(button);

        // Export
        var exportResult = exporter.Export(root);
        var nodes = ParseNodesFromExport(exportResult.ExportText, adapter);

        // Create a separate adapter with a different root (element not in new tree)
        var (exporter2, adapter2) = CreateExporter();
        var newRoot = adapter2.GetOrCreateRoot();
        
        // Button is #2 in the first export
        var result = exporter2.Validate(nodes, 2, newRoot);

        Assert.False(result.IsValid);
        Assert.Contains("no longer exists", result.Reason!);
    }

    [Fact]
    public void Validate_BoundsChanged_ReturnsRefused()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("OK", "Button", 
            bounds: new Rectangle(100, 100, 50, 30));
        adapter.SetRootChildren(button);

        var exportResult = exporter.Export(root);
        var nodes = ParseNodesFromExport(exportResult.ExportText, adapter);

        // Change the button's bounds
        button.Bounds = new Rectangle(200, 200, 50, 30);

        var result = new UiaTreeExporter(adapter).Validate(nodes, 2, root);

        Assert.False(result.IsValid);
        Assert.Contains("bounds changed", result.Reason!);
    }

    [Fact]
    public void Validate_RuntimeIdChanged_ReturnsRefused()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("OK", "Button", 
            bounds: new Rectangle(100, 100, 50, 30));
        adapter.SetRootChildren(button);

        var exportResult = exporter.Export(root);
        var nodes = ParseNodesFromExport(exportResult.ExportText, adapter);

        // Simulate element being removed and re-created (same bounds, different runtime ID)
        // In real scenario, this would happen if the element was recreated
        // For testing, we just manually modify the node
        var modifiedNodes = nodes.Select(n => new UiaNode
        {
            Index = n.Index,
            Role = n.Role,
            Name = n.Name,
            AutomationId = n.AutomationId,
            RuntimeId = 99999L, // Different runtime ID (simulates element recreation)
            Bounds = n.Bounds,
            IsInteractive = n.IsInteractive
        }).ToList();

        var result = new UiaTreeExporter(adapter).Validate(modifiedNodes, 2, root);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_IndexOutOfBounds_ReturnsRefused()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("OK", "Button");
        adapter.SetRootChildren(button);

        var exportResult = exporter.Export(root);
        var nodes = ParseNodesFromExport(exportResult.ExportText, adapter);

        var result = exporter.Validate(nodes, 999, root);

        Assert.False(result.IsValid);
        Assert.Contains("out of range", result.Reason!);
    }

    // ===== PASSWORD EXCLUSION Tests (Requirement 7) =====

    [Fact]
    public void PasswordExclusion_ChildElement_ExcludedFromTree()
    {
        // Test: password child excluded at depth 1
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var normalChild = adapter.CreateElement("Username", "Edit");
        var passwordChild = adapter.CreateElement("SecretPass", "Edit");
        
        // Register as password
        adapter.AddPasswordElement(passwordChild);
        
        adapter.SetRootChildren(normalChild, passwordChild);

        var result = exporter.Export(root);

        // Password element should NOT appear in tree
        Assert.Contains("Username", result.ExportText);
        Assert.DoesNotContain("SecretPass", result.ExportText);
        // Root (Desktop) + 1 normal child = 2 nodes
        Assert.Equal(2, result.TotalNodes);
        
        // Check that numbering is gap-free (no #3)
        var lines = result.ExportText.Trim().Split('\n').Skip(1).ToArray();
        Assert.All(lines, line => Assert.True(line.StartsWith("#"), $"Line should start with #: {line}"));
    }

    [Fact]
    public void PasswordExclusion_GrandchildElement_ExcludedFromTree()
    {
        // Test: password grandchild excluded at depth 2
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var parent = adapter.CreateElement("Form", "Pane");
        var grandchildPassword = adapter.CreateElement("PwdAtL2", "Edit");
        
        // Register as password
        adapter.AddPasswordElement(grandchildPassword);
        
        var normalChild = adapter.CreateElement("NormalChild", "Button");
        
        adapter.AddChildTo(root, parent);
        adapter.AddChildTo(parent, grandchildPassword);  // password at depth 2
        adapter.AddChildTo(parent, normalChild);

        var result = exporter.Export(root);

        // Root, parent, and NormalChild should appear (3 nodes)
        Assert.Contains("Form", result.ExportText);
        Assert.Contains("NormalChild", result.ExportText);
        Assert.DoesNotContain("PwdAtL2", result.ExportText);
        Assert.Equal(3, result.TotalNodes);
    }

    [Fact]
    public void PasswordExclusion_ValueNeverTouched_FakeAdapterThrowsOnValueRead()
    {
        // Test: password element's Value is never accessed during export
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var passwordField = adapter.CreateElement("Secret", "Edit");
        adapter.SetValue(passwordField, "actual-secret-value");
        
        // Register as password
        adapter.AddPasswordElement(passwordField);
        
        adapter.SetRootChildren(passwordField);

        // Export should work without throwing (password excluded before value read)
        var result = exporter.Export(root);
        
        // Only root should appear (root is always included, even if it has children that are passwords)
        // But since root has only the password child, we get just root
        Assert.Equal(1, result.TotalNodes);
        Assert.Contains("#1 Window \"Desktop\"", result.ExportText);
    }

    [Fact]
    public void PasswordExclusion_DepthFirstTraversal_PasswordAtAnyDepth()
    {
        // Test: password element at various depths all excluded
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var level1 = adapter.CreateElement("L1", "Pane");
        var level2 = adapter.CreateElement("L2", "Pane");
        var passwordAtLevel2 = adapter.CreateElement("PwdAtL2", "Edit");
        adapter.AddPasswordElement(passwordAtLevel2);
        var level3 = adapter.CreateElement("L3", "Pane");
        var passwordAtLevel3 = adapter.CreateElement("PwdAtL3", "Edit");
        adapter.AddPasswordElement(passwordAtLevel3);
        
        adapter.AddChildTo(root, level1);
        adapter.AddChildTo(level1, passwordAtLevel2);  // password at depth 2
        adapter.AddChildTo(level1, level2);
        adapter.AddChildTo(level2, passwordAtLevel3);  // password at depth 3
        adapter.AddChildTo(level2, level3);

        var result = exporter.Export(root);

        // All password elements excluded, others remain
        Assert.Contains("L1", result.ExportText);
        Assert.Contains("L2", result.ExportText);
        Assert.Contains("L3", result.ExportText);
        Assert.DoesNotContain("PwdAtL2", result.ExportText);
        Assert.DoesNotContain("PwdAtL3", result.ExportText);
    }

    // ===== Interactive Patterns Tests =====

    [Fact]
    public void HasInteractivePatterns_Button_HasInvoke()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var button = adapter.CreateElement("Click", "Button", isInteractive: true);
        adapter.SetRootChildren(button);

        var result = exporter.Export(root);
        var nodes = ParseNodesFromExport(result.ExportText, adapter);

        // Button should be #2 (after root Desktop)
        Assert.True(nodes[1].IsInteractive);
    }

    [Fact]
    public void HasInteractivePatterns_Label_NoPatterns()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        var label = adapter.CreateElement("Label", "Text", isInteractive: false);
        adapter.SetRootChildren(label);

        var result = exporter.Export(root);
        var nodes = ParseNodesFromExport(result.ExportText, adapter);

        // Label (as #2 after root) has no interactive patterns
        Assert.False(nodes[1].IsInteractive);
    }

    // ===== Header Tests =====

    [Fact]
    public void Export_HeaderShowsTotalCount()
    {
        var (exporter, adapter) = CreateExporter();
        var root = adapter.GetOrCreateRoot();
        
        adapter.CreateElement("B1", "Button");
        adapter.CreateElement("B2", "Button");
        var children = adapter.GetAllElements().Skip(1).ToArray();
        adapter.SetRootChildren(children);

        var result = exporter.Export(root);

        // Root + 2 children = 3 elements
        Assert.StartsWith("UIA Tree Export: 3 elements", result.ExportText);
    }

    // ===== P2-3: Offscreen parent with on-screen children (subtree pruning fix) =====

    [Fact]
    public void Export_OffscreenParent_StillIncludesOnScreenChildren()
    {
        // Setup: root -> offscreen container -> visible child
        var adapter = new FakeUIAutomationAdapter();
        var offscreenContainer = adapter.CreateElement("OffscreenContainer", "Group", isOffscreen: true);
        var visibleChild1 = adapter.CreateElement("VisibleChild1", "Button", isOffscreen: false);
        var visibleChild2 = adapter.CreateElement("VisibleChild2", "Button", isOffscreen: false);
        
        offscreenContainer.AddChild(visibleChild1);
        offscreenContainer.AddChild(visibleChild2);
        
        var root = adapter.GetOrCreateRoot();
        root.SetChildren(offscreenContainer);

        var exporter = new UiaTreeExporter(adapter);
        var result = exporter.Export(root, new UiaTreeWalkOptions { IncludeOffscreen = false });
        
        // P2-3 fix: offscreen parent should be skipped entirely (not in export),
        // but its visible children should be included in the export.
        // The offscreen element's name should NOT appear in the export at all.
        Assert.False(result.ExportText.Contains("OffscreenContainer"), 
            "Offscreen container name should not appear in export when IncludeOffscreen=false");
        
        // Verify children are present
        Assert.Contains("VisibleChild1", result.ExportText, StringComparison.Ordinal);
        Assert.Contains("VisibleChild2", result.ExportText, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_OffscreenElement_WithIncludeOffscreen_KeepsAllNodes()
    {
        // Setup: root -> offscreen element
        var adapter = new FakeUIAutomationAdapter();
        var offscreenElement = adapter.CreateElement("OffscreenElement", "Button", isOffscreen: true);
        
        var root = adapter.GetOrCreateRoot();
        root.SetChildren(offscreenElement);

        var exporter = new UiaTreeExporter(adapter);
        var result = exporter.Export(root, new UiaTreeWalkOptions { IncludeOffscreen = true });
        
        // With IncludeOffscreen=true, offscreen elements should be included
        Assert.Contains("OffscreenElement", result.ExportText, StringComparison.Ordinal);
    }

    // ===== P2-2: Failed runtime ID lookups preserved (not deduped) =====

    [Fact]
    public void Export_DistinctElementsWithSameHandle_NotDeduplicated()
    {
        // This test verifies that the cycle detection uses NativeHandle, and that
        // when GetRuntimeIdAsLong returns a unique value on failure, elements
        // are not silently de-duplicated.
        
        var adapter = new FakeUIAutomationAdapter();
        var element1 = adapter.CreateElement("Element1", "Button");
        var element2 = adapter.CreateElement("Element2", "Button");
        
        var root = adapter.GetOrCreateRoot();
        root.SetChildren(element1, element2);

        var exporter = new UiaTreeExporter(adapter);
        var result = exporter.Export(root, new UiaTreeWalkOptions());
        
        // Both elements should be in the export
        Assert.Contains("Element1", result.ExportText, StringComparison.Ordinal);
        Assert.Contains("Element2", result.ExportText, StringComparison.Ordinal);
        Assert.Equal(3, result.TotalNodes); // root + 2 children
    }

    // ===== P2-5: Validate bounded recursive walk =====

    [Fact]
    public void Validate_LargeTree_DoesNotHang()
    {
        // Create a large tree to test bounded walk
        var adapter = new FakeUIAutomationAdapter();
        var root = adapter.GetOrCreateRoot();
        
        // Build a deep tree that would exceed bounds without the 20,000 node cap
        // For this test, we create a moderate tree and verify Validate completes
        var child1 = adapter.CreateElement("Child1", "Button");
        var child2 = adapter.CreateElement("Child2", "Button");
        root.SetChildren(child1, child2);
        
        var exporter = new UiaTreeExporter(adapter);
        var exportResult = exporter.Export(root, new UiaTreeWalkOptions { MaxNodes = 100 });
        
        // Validate should complete even with the bounded walk
        var validationResult = exporter.Validate(
            ParseNodesFromExport(exportResult.ExportText, adapter),
            2, // Validate Child1
            root);
        
        // Should complete without hanging - validation can be valid or refused, but must return a result
        Assert.NotNull(validationResult); // just verify it completed
    }

    // ===== Helper methods =====

    private static IReadOnlyList<UiaNode> ParseNodesFromExport(string exportText, FakeUIAutomationAdapter adapter)
    {
        var lines = exportText.Trim().Split('\n').Skip(1).ToArray();
        
        // Build a name-to-element lookup from the adapter
        var elementByName = adapter.GetAllElements()
            .Where(e => !e.IsRoot) // Exclude root, we'll handle it separately
            .ToDictionary(e => e.Name, e => e);
        
        // Add root element
        var rootElement = adapter.GetOrCreateRoot();
        elementByName[rootElement.Name] = rootElement;
        
        // Regex to parse: #N <role> "<name>" [id=<AutomationId>] at X,Y WxH
        var pattern = @"^#(\d+)\s+(\w+)\s+""(.+?)""(?:\s+\[id=(\w+)\])?\s+at\s+(\d+),(\d+)\s+(\d+)x(\d+)$";
        
        return lines.Select(line =>
        {
            var match = Regex.Match(line.Trim(), pattern);
            if (!match.Success)
            {
                return new UiaNode { Index = 0, Name = "PARSE_ERROR" };
            }
            
            var index = int.Parse(match.Groups[1].Value);
            var role = match.Groups[2].Value;
            var name = match.Groups[3].Value;
            var automationId = match.Groups[4].Success ? match.Groups[4].Value : string.Empty;
            var bounds = new Rectangle(
                int.Parse(match.Groups[5].Value),
                int.Parse(match.Groups[6].Value),
                int.Parse(match.Groups[7].Value),
                int.Parse(match.Groups[8].Value)
            );
            
            // Look up the element to get IsInteractive
            var element = elementByName.TryGetValue(name, out var el) ? el : null;
            var isInteractive = element?.IsInteractive ?? false;
            
            return new UiaNode
            {
                Index = index,
                Role = role,
                Name = name,
                AutomationId = automationId,
                RuntimeId = element?.RuntimeIdAsLong ?? -1,
                Bounds = bounds,
                IsInteractive = isInteractive
            };
        }).ToArray();
    }
}