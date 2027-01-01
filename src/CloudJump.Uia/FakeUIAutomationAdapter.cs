using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace CloudJump.Uia;

/// <summary>
/// Fake adapter for unit testing — uses in-memory tree structures.
/// </summary>
public sealed class FakeUIAutomationAdapter : IUIAutomationAdapter
{
    private readonly Dictionary<object, FakeElement> _elements = new();
    private readonly HashSet<FakeElement> _passwordElements = new();
    private int _nextId = 1;

    public FakeUIAutomationAdapter()
    {
        // Create a root element with runtime ID 0
        // Root: Id=0, RuntimeIdAsLong=0
        var root = new FakeElement(this, "Desktop", "Window", 0L, new Rectangle(0, 0, 1920, 1080), isRoot: true);
        AddElement(root);
    }

    public long GenerateRuntimeId()
    {
        return _nextId++;
    }

    public void AddPasswordElement(FakeElement element)
    {
        _passwordElements.Add(element);
    }

    // ===== IUIAutomationAdapter implementation =====

    public IUIElement? GetRootElement(IntPtr windowHandle)
    {
        // Return the root element
        return _elements.Values.FirstOrDefault(e => e.IsRoot);
    }

    public IUIElement? GetElementByRuntimeId(int[] runtimeId)
    {
        // Convert from int array to long (reverse of RuntimeIdToArray in exporter)
        long targetId;
        if (runtimeId.Length == 0)
            targetId = 0;
        else if (runtimeId.Length == 1)
            targetId = runtimeId[0]; // Handle simple IDs passed directly in tests
        else
            targetId = ((long)runtimeId[0] << 32) | ((uint)runtimeId[1]);
        
        return _elements.Values.FirstOrDefault(e => e.RuntimeIdAsLong == targetId);
    }

    public bool IsPasswordElement(IUIElement element)
    {
        return element is FakeElement wrapper && _passwordElements.Contains(wrapper);
    }

    public Rectangle GetBoundingRectangle(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.Bounds,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public string GetControlTypeName(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.Role,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public string GetName(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.Name,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public string GetAutomationId(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.AutomationId,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public long GetRuntimeIdAsLong(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.RuntimeIdAsLong,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    /// <summary>
    /// FIX CJ-P0-4: the full runtime ID as an int array. The fake stores single
    /// long IDs, so the array form is the same 2-int packing the exporter's
    /// legacy RuntimeIdToArray uses ({high, low}), keeping round-trips stable.
    /// </summary>
    public int[] GetFullRuntimeId(IUIElement element)
    {
        long value = GetRuntimeIdAsLong(element);
        return new[] { (int)(value >> 32), unchecked((int)(value & 0xFFFFFFFF)) };
    }

    public bool IsOffscreen(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.IsOffscreen,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public bool HasInteractivePatterns(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.IsInteractive,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public IReadOnlyList<IUIElement> GetChildren(IUIElement element)
    {
        return element switch
        {
            FakeElement wrapper => wrapper.Children.Cast<IUIElement>().ToArray(),
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    public string? TryGetValue(IUIElement element)
    {
        // If password element, throw (asserts we don't read password values)
        if (IsPasswordElement(element))
        {
            throw new InvalidOperationException("Cannot read value from password element");
        }

        return element switch
        {
            FakeElement wrapper => wrapper.Value,
            _ => throw new ArgumentException("Invalid element type")
        };
    }

    // ===== Test helper methods =====

    public FakeElement GetOrCreateRoot()
    {
        return _elements.Values.First(e => e.IsRoot);
    }

    public FakeElement CreateElement(string name, string role, string automationId = "", 
        Rectangle? bounds = null, bool isInteractive = false, bool isOffscreen = false)
    {
        var runtimeId = GenerateRuntimeId();
        var element = new FakeElement(this, name, role, runtimeId, 
            bounds ?? new Rectangle(100, 100, 200, 30), isInteractive, isOffscreen);
        element.SetAutomationId(automationId);
        AddElement(element);
        return element;
    }

    private void AddElement(FakeElement element)
    {
        _elements[element.Id] = element;
    }

    /// <summary>Test hook: simulates an element vanishing (stale reference).</summary>
    public void RemoveElement(FakeElement element)
    {
        _elements.Remove(element.Id);
    }

    public void SetRootChildren(params FakeElement[] children)
    {
        var root = GetOrCreateRoot();
        root.SetChildren(children);
    }

    public void AddChildTo(FakeElement parent, FakeElement child)
    {
        parent.AddChild(child);
    }

    public void SetOffscreen(FakeElement element, bool isOffscreen)
    {
        element.IsOffscreen = isOffscreen;
    }

    public void SetValue(FakeElement element, string? value)
    {
        element.Value = value;
    }

    public IReadOnlyList<FakeElement> GetAllElements() => _elements.Values.ToList();
}

/// <summary>
/// Fake element implementation — implements IUIElement directly for test simplicity.
/// </summary>
public class FakeElement : IUIElement
{
    internal readonly FakeUIAutomationAdapter Adapter;
    internal readonly object Id;
    public string Name { get; }
    public string Role { get; }
    public string AutomationId { get; private set; } = string.Empty;
    public Rectangle Bounds { get; set; }
    public bool IsInteractive { get; set; }
    public bool IsOffscreen { get; set; }
    public bool IsRoot { get; }
    public List<FakeElement> Children { get; } = new();
    public string? Value { get; set; }

    public long RuntimeIdAsLong { get; }

    public FakeElement(FakeUIAutomationAdapter adapter, string name, string role, long runtimeId,
        Rectangle bounds, bool isInteractive = false, bool isOffscreen = false, bool isRoot = false)
    {
        Adapter = adapter;
        // Use runtimeId for both Id and RuntimeIdAsLong for consistency
        Id = runtimeId;
        Name = name;
        Role = role;
        RuntimeIdAsLong = runtimeId;
        Bounds = bounds;
        IsInteractive = isInteractive;
        IsOffscreen = isOffscreen;
        IsRoot = isRoot;
    }

    public void SetAutomationId(string id) => AutomationId = id;
    public void SetChildren(params FakeElement[] children) => Children.AddRange(children);
    public void AddChild(FakeElement child) => Children.Add(child);

    // IUIElement implementation
    public object NativeHandle => Id;
}