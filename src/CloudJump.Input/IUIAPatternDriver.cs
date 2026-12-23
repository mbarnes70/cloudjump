using System.Drawing;
using CloudJump.Uia;

namespace CloudJump.Input;

/// <summary>
/// UIA patterns the input service can dispatch against, in the dispatch
/// order used by background mode (DESIGN.md §6.3).
/// </summary>
public enum PatternKind
{
    Invoke,
    Toggle,
    SelectionItem,
    ExpandCollapse,
    Value,
    Focus,
    Scroll
}

/// <summary>Direction for scroll operations.</summary>
public enum ScrollDirection
{
    Up,
    Down,
    Left,
    Right
}

/// <summary>Outcome of one UIA pattern call.</summary>
public sealed record PatternResult
{
    public required bool Ok { get; init; }
    public string? Error { get; init; }

    public static PatternResult Success() => new() { Ok = true };

    public static PatternResult Failure(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// The UIA-pattern seam. The real implementation resolves
/// IUIAutomationElement patterns; tests use <see cref="FakeUIAPatternDriver"/>.
/// </summary>
public interface IUIAPatternDriver
{
    /// <summary>True when the element supports the given pattern.</summary>
    bool Supports(IUIElement element, PatternKind kind);

    PatternResult Invoke(IUIElement element);

    PatternResult Toggle(IUIElement element);

    PatternResult SelectItem(IUIElement element);

    /// <summary>ExpandCollapsePattern: set the element expanded/collapsed.</summary>
    PatternResult SetExpandCollapse(IUIElement element, bool expanded);

    /// <summary>ValuePattern.SetValue — used for SetValue actions.</summary>
    PatternResult SetValue(IUIElement element, string value);

    /// <summary>SetFocus on the element.</summary>
    PatternResult SetFocus(IUIElement element);

    /// <summary>Center of the element's bounding rect in physical screen pixels.</summary>
    Point GetElementCenter(IUIElement element);

    /// <summary>ScrollPattern.Scroll — scroll the element by amount.</summary>
    PatternResult Scroll(IUIElement element, ScrollDirection direction, int amount);
}