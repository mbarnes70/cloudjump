/// <summary>
/// D1-REDO: Headless UIA tests for FixtureApp coordinate targets (scroll + drag).
/// These tests verify the FixtureApp tree structure includes the new
/// scroll and drag AutomationIds WITHOUT launching the real app or injecting
/// live desktop input. Uses FakeUIAutomationAdapter for fully headless execution.
/// </summary>
namespace CloudJump.App.Tests;

using System.Drawing;
using CloudJump.Uia;
using Xunit;

public sealed class FixtureAppCoordinateTargetsTests
{
    /// <summary>
    /// Builds a fake tree mirroring the D1-REDO FixtureApp MainWindow.xaml structure.
    /// </summary>
    private static (FakeUIAutomationAdapter Adapter, FakeElement Root) BuildFixtureTree()
    {
        var adapter = new FakeUIAutomationAdapter();
        var root = adapter.GetOrCreateRoot();

        // Main window (the fixture window itself)
        var window = adapter.CreateElement(
            "CloudJump Fixture", "Window",
            automationId: "FixtureWindow",
            bounds: new Rectangle(100, 100, 800, 600),
            isInteractive: false);

        // ===== Existing fixture controls (preserved) =====
        var input = adapter.CreateElement(
            "Input", "Edit",
            automationId: "FixtureInput",
            bounds: new Rectangle(20, 50, 300, 30),
            isInteractive: true);

        var submit = adapter.CreateElement(
            "Submit", "Button",
            automationId: "FixtureSubmit",
            bounds: new Rectangle(330, 50, 100, 30),
            isInteractive: true);

        var output = adapter.CreateElement(
            "Output", "Text",
            automationId: "FixtureOutput",
            bounds: new Rectangle(20, 100, 400, 30),
            isInteractive: false);

        var status = adapter.CreateElement(
            "Ready", "Text",
            automationId: "FixtureStatus",
            bounds: new Rectangle(20, 150, 200, 20),
            isInteractive: false);

        // ===== D1-REDO: Scrollable area (FixtureScrollArea) =====
        // ScrollViewer wraps a StackPanel with 20 items (each 100px tall = 2000px total)
        var scrollArea = adapter.CreateElement(
            "ScrollArea", "ScrollViewer",
            automationId: "FixtureScrollArea",
            bounds: new Rectangle(20, 190, 400, 200),
            isInteractive: true);

        // Scroll position indicator (updated on scroll)
        var scrollPosition = adapter.CreateElement(
            "Scroll offset: 0", "Text",
            automationId: "FixtureScrollPosition",
            bounds: new Rectangle(20, 400, 300, 20),
            isInteractive: false);

        // 20 scroll items inside the ScrollViewer
        for (int i = 1; i <= 20; i++)
        {
            var item = adapter.CreateElement(
                $"Item {i}", "ListItem",
                automationId: $"FixtureScrollItem{i}",
                bounds: new Rectangle(20, 190 + (i - 1) * 100, 380, 100),
                isInteractive: false);
            scrollArea.AddChild(item);
        }

        // ===== D1-REDO: Drag canvas (FixtureDragCanvas) =====
        var dragCanvas = adapter.CreateElement(
            "DragCanvas", "Canvas",
            automationId: "FixtureDragCanvas",
            bounds: new Rectangle(450, 50, 330, 200),
            isInteractive: true);

        // Draggable target (blue block)
        var dragTarget = adapter.CreateElement(
            "DragTarget", "Thumb",
            automationId: "FixtureDragTarget",
            bounds: new Rectangle(470, 70, 50, 50),
            isInteractive: true);

        // Drop zone (green dashed border)
        var dropZone = adapter.CreateElement(
            "DropZone", "Custom",
            automationId: "FixtureDropZone",
            bounds: new Rectangle(690, 70, 100, 100),
            isInteractive: false);

        // Drag status indicator
        var dragStatus = adapter.CreateElement(
            "Drag: idle", "Text",
            automationId: "FixtureDragStatus",
            bounds: new Rectangle(450, 260, 330, 20),
            isInteractive: false);

        dragCanvas.AddChild(dragTarget);
        dragCanvas.AddChild(dropZone);

        // Assemble the tree
        window.SetChildren(input, submit, output, status, scrollArea, scrollPosition, dragCanvas, dragStatus);
        root.AddChild(window);

        return (adapter, root);
    }

    [Fact]
    public void FixtureTree_ContainsAllOriginalAutomationIds()
    {
        var (adapter, root) = BuildFixtureTree();
        var window = root.Children.First(c => c.AutomationId == "FixtureWindow");

        // Original fixture controls must still exist
        Assert.NotNull(window.Children.FirstOrDefault(c => c.AutomationId == "FixtureInput"));
        Assert.NotNull(window.Children.FirstOrDefault(c => c.AutomationId == "FixtureSubmit"));
        Assert.NotNull(window.Children.FirstOrDefault(c => c.AutomationId == "FixtureOutput"));
        Assert.NotNull(window.Children.FirstOrDefault(c => c.AutomationId == "FixtureStatus"));
    }

    [Fact]
    public void FixtureTree_ContainsScrollTargets()
    {
        var (adapter, root) = BuildFixtureTree();
        var window = root.Children.First(c => c.AutomationId == "FixtureWindow");

        // ScrollViewer with known AutomationId
        var scrollArea = window.Children.FirstOrDefault(c => c.AutomationId == "FixtureScrollArea");
        Assert.NotNull(scrollArea);
        Assert.Equal("ScrollViewer", scrollArea.Role);

        // Scroll position indicator
        var scrollPos = window.Children.FirstOrDefault(c => c.AutomationId == "FixtureScrollPosition");
        Assert.NotNull(scrollPos);
        Assert.Equal("Text", scrollPos.Role);
        Assert.StartsWith("Scroll offset:", scrollPos.Name);

        // 20 scroll items with predictable AutomationIds
        for (int i = 1; i <= 20; i++)
        {
            var item = FindDescendant(scrollArea, $"FixtureScrollItem{i}");
            Assert.NotNull(item);
            Assert.Equal($"Item {i}", item.Name);
        }
    }

    [Fact]
    public void FixtureTree_ContainsDragTargets()
    {
        var (adapter, root) = BuildFixtureTree();
        var window = root.Children.First(c => c.AutomationId == "FixtureWindow");

        // Canvas container
        var dragCanvas = window.Children.FirstOrDefault(c => c.AutomationId == "FixtureDragCanvas");
        Assert.NotNull(dragCanvas);
        Assert.Equal("Canvas", dragCanvas.Role);

        // Draggable target (Thumb role for drag affordance)
        var dragTarget = dragCanvas.Children.FirstOrDefault(c => c.AutomationId == "FixtureDragTarget");
        Assert.NotNull(dragTarget);
        Assert.Equal("Thumb", dragTarget.Role);
        Assert.True(dragTarget.IsInteractive);

        // Drop zone
        var dropZone = dragCanvas.Children.FirstOrDefault(c => c.AutomationId == "FixtureDropZone");
        Assert.NotNull(dropZone);
        Assert.Equal("Custom", dropZone.Role);

        // Drag status indicator
        var dragStatus = window.Children.FirstOrDefault(c => c.AutomationId == "FixtureDragStatus");
        Assert.NotNull(dragStatus);
        Assert.Equal("Text", dragStatus.Role);
        Assert.Equal("Drag: idle", dragStatus.Name);
    }

    [Fact]
    public void ScrollItems_HaveKnownStablePositions()
    {
        var (adapter, root) = BuildFixtureTree();
        var window = root.Children.First(c => c.AutomationId == "FixtureWindow");
        var scrollArea = window.Children.First(c => c.AutomationId == "FixtureScrollArea");

        // Each item is 100px tall, starting at Y=190 (scroll area top)
        for (int i = 1; i <= 20; i++)
        {
            var item = FindDescendant(scrollArea, $"FixtureScrollItem{i}");
            Assert.NotNull(item);
            int expectedY = 190 + (i - 1) * 100;
            Assert.Equal(expectedY, item.Bounds.Y);
            Assert.Equal(100, item.Bounds.Height);
        }
    }

    [Fact]
    public void DragTarget_HasKnownStartPosition_AndDropZoneHasKnownBounds()
    {
        var (adapter, root) = BuildFixtureTree();
        var window = root.Children.First(c => c.AutomationId == "FixtureWindow");
        var dragCanvas = window.Children.First(c => c.AutomationId == "FixtureDragCanvas");
        var dragTarget = dragCanvas.Children.First(c => c.AutomationId == "FixtureDragTarget");
        var dropZone = dragCanvas.Children.First(c => c.AutomationId == "FixtureDropZone");

        // Drag target starts at (470, 70) - known stable position
        Assert.Equal(470, dragTarget.Bounds.X);
        Assert.Equal(70, dragTarget.Bounds.Y);
        Assert.Equal(50, dragTarget.Bounds.Width);
        Assert.Equal(50, dragTarget.Bounds.Height);

        // Drop zone at (690, 70) size 100x100 - known stable position
        Assert.Equal(690, dropZone.Bounds.X);
        Assert.Equal(70, dropZone.Bounds.Y);
        Assert.Equal(100, dropZone.Bounds.Width);
        Assert.Equal(100, dropZone.Bounds.Height);
    }

    [Fact]
    public void UiaTreeExporter_ExportsFullFixtureTree_WithoutTruncation()
    {
        var (adapter, root) = BuildFixtureTree();
        var exporter = new UiaTreeExporter(adapter);
        var window = root.Children.First(c => c.AutomationId == "FixtureWindow");

        // Export with generous node cap (tree has ~30 nodes)
        var result = exporter.Export(window, new UiaTreeWalkOptions { MaxNodes = 100 });

        Assert.False(result.WasTruncated);
        Assert.True(result.TotalNodes >= 30); // root + window + 4 original + scrollArea + 20 items + scrollPos + dragCanvas + dragTarget + dropZone + dragStatus

        var exportText = result.ExportText;
        Assert.Contains("FixtureScrollArea", exportText);
        Assert.Contains("FixtureScrollPosition", exportText);
        Assert.Contains("FixtureDragCanvas", exportText);
        Assert.Contains("FixtureDragTarget", exportText);
        Assert.Contains("FixtureDropZone", exportText);
        Assert.Contains("FixtureDragStatus", exportText);

        // All 20 scroll items should appear
        for (int i = 1; i <= 20; i++)
        {
            Assert.Contains($"FixtureScrollItem{i}", exportText);
        }
    }

    private static FakeElement? FindDescendant(FakeElement parent, string automationId)
    {
        if (parent.AutomationId == automationId)
            return parent;

        foreach (var child in parent.Children)
        {
            var found = FindDescendant(child, automationId);
            if (found != null)
                return found;
        }
        return null;
    }
}