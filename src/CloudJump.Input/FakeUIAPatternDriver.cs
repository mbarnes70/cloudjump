using System.Drawing;
using CloudJump.Uia;

namespace CloudJump.Input;

/// <summary>
/// Fake pattern driver for headless tests: patterns are declared per-element
/// and every call is recorded so dispatch order can be asserted.
/// </summary>
public sealed class FakeUIAPatternDriver : IUIAPatternDriver
{
    private readonly Dictionary<object, HashSet<PatternKind>> _supported = new();

    /// <summary>Ordered log of every pattern call: (kind, element's NativeHandle).</summary>
    public List<(PatternKind Kind, object Element)> Calls { get; } = new();

    public int InvokeCount { get; private set; }
    public int ToggleCount { get; private set; }
    public int SelectCount { get; private set; }
    public int ExpandCollapseCount { get; private set; }
    public int SetValueCount { get; private set; }
    public int FocusCount { get; private set; }
    public int ScrollCount { get; private set; }
    public List<string> SetValueCalls { get; } = new();
    public List<bool> ExpandCollapseStates { get; } = new();
    public List<(ScrollDirection Direction, int Amount)> ScrollCalls { get; } = new();

    /// <summary>Per-element centers (defaults to (100,100) when unset).</summary>
    public Dictionary<object, Point> ElementCenters { get; } = new();
    public Point DefaultCenter { get; set; } = new(100, 100);

    public bool MakeCallsFail { get; set; }

    public FakeUIAPatternDriver Support(IUIElement element, params PatternKind[] kinds)
    {
        var key = element.NativeHandle;
        if (!_supported.TryGetValue(key, out var set))
            _supported[key] = set = new HashSet<PatternKind>();
        foreach (var k in kinds)
            set.Add(k);
        return this;
    }

    public bool Supports(IUIElement element, PatternKind kind)
    {
        // SetFocus is a method on every element, not a pattern query.
        if (kind == PatternKind.Focus)
            return true;
        return _supported.TryGetValue(element.NativeHandle, out var set) && set.Contains(kind);
    }

    public PatternResult Invoke(IUIElement element)
    {
        Calls.Add((PatternKind.Invoke, element.NativeHandle));
        InvokeCount++;
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }

    public PatternResult Toggle(IUIElement element)
    {
        Calls.Add((PatternKind.Toggle, element.NativeHandle));
        ToggleCount++;
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }

    public PatternResult SelectItem(IUIElement element)
    {
        Calls.Add((PatternKind.SelectionItem, element.NativeHandle));
        SelectCount++;
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }

    public PatternResult SetExpandCollapse(IUIElement element, bool expanded)
    {
        Calls.Add((PatternKind.ExpandCollapse, element.NativeHandle));
        ExpandCollapseCount++;
        ExpandCollapseStates.Add(expanded);
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }

    public PatternResult SetValue(IUIElement element, string value)
    {
        Calls.Add((PatternKind.Value, element.NativeHandle));
        SetValueCount++;
        SetValueCalls.Add(value);
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }

    public PatternResult SetFocus(IUIElement element)
    {
        Calls.Add((PatternKind.Focus, element.NativeHandle));
        FocusCount++;
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }

    public Point GetElementCenter(IUIElement element)
    {
        return ElementCenters.TryGetValue(element.NativeHandle, out var p) ? p : DefaultCenter;
    }

    public PatternResult Scroll(IUIElement element, ScrollDirection direction, int amount)
    {
        Calls.Add((PatternKind.Scroll, element.NativeHandle));
        ScrollCount++;
        ScrollCalls.Add((direction, amount));
        return MakeCallsFail ? PatternResult.Failure("forced failure") : PatternResult.Success();
    }
}