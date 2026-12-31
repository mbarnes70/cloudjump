using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace CloudJump.Uia;

/// <summary>
/// Real UIA COM adapter — wraps UIAutomationClient COM for .NET 10 on Windows.
///
/// Uses the <c>Interop.UIAutomationClient</c> NuGet package (typed COM interop),
/// which bakes in the correct CUIAutomation CLSID. The earlier approach —
/// <c>Type.GetTypeFromCLSID</c> with a hand-written GUID plus <c>dynamic</c>
/// late-binding — failed at runtime with REGDB_E_CLASSNOTREG because the GUID was
/// not a registered CLSID, and several late-bound member names did not exist.
///
/// The public <see cref="IUIAutomationAdapter"/> surface is unchanged. COM
/// construction failure degrades gracefully (methods return null/empty) rather
/// than throwing, so the type initializer can never poison the app domain.
/// </summary>
internal sealed class RealUIAutomationAdapter : IUIAutomationAdapter
{
    // UIA pattern IDs (UIAutomationClient.h / UIA_PatternIds).
    private const int InvokePatternId = 10000;
    private const int ExpandCollapsePatternId = 10005;
    private const int TogglePatternId = 10015;
    private const int ValuePatternId = 10002;
    private const int SelectionItemPatternId = 10010;

    // Upper bound on nodes visited when re-resolving an element by runtime ID
    // (UIA has no direct element-from-runtime-ID lookup, so we walk the tree).
    private const int MaxRuntimeIdWalkNodes = 20000;

    // Control type name mapping (UIA_ControlTypeIds, UIAutomationClient.h).
    // The Phase-4 VM drive caught a shifted/truncated table here: 50007+ were
    // mislabelled and 50030 (Document) / 50033 (Pane) were missing entirely,
    // so exports said "Control50030" and no typeable target could be found.
    private static readonly Dictionary<int, string> ControlTypeNames = new()
    {
        { 50000, "Button" }, { 50001, "Calendar" }, { 50002, "CheckBox" }, { 50003, "ComboBox" },
        { 50004, "Edit" }, { 50005, "Hyperlink" }, { 50006, "Image" }, { 50007, "ListItem" },
        { 50008, "List" }, { 50009, "Menu" }, { 50010, "MenuBar" }, { 50011, "MenuItem" },
        { 50012, "ProgressBar" }, { 50013, "RadioButton" }, { 50014, "ScrollBar" }, { 50015, "Slider" },
        { 50016, "Spinner" }, { 50017, "StatusBar" }, { 50018, "Tab" }, { 50019, "TabItem" },
        { 50020, "Text" }, { 50021, "ToolBar" }, { 50022, "ToolTip" }, { 50023, "Tree" },
        { 50024, "TreeItem" }, { 50025, "Custom" }, { 50026, "Group" }, { 50027, "Thumb" },
        { 50028, "DataGrid" }, { 50029, "DataItem" }, { 50030, "Document" }, { 50031, "SplitButton" },
        { 50032, "Window" }, { 50033, "Pane" }, { 50034, "Header" }, { 50035, "HeaderItem" },
        { 50036, "Table" }, { 50037, "TitleBar" }, { 50038, "Separator" }, { 50039, "SemanticZoom" },
        { 50040, "AppBar" }
    };

    private readonly IUIAutomation? _automation;

    public RealUIAutomationAdapter()
    {
        try
        {
            _automation = new CUIAutomationClass();
        }
        catch
        {
            // COM unavailable (e.g. non-Windows or missing UIAutomationCore).
            // Degrade gracefully instead of throwing from the constructor.
            _automation = null;
        }
    }

    /// <summary>Get the root element for a window handle.</summary>
    public IUIElement? GetRootElement(IntPtr windowHandle)
    {
        if (_automation is null) return null;
        try
        {
            var element = _automation.ElementFromHandle(windowHandle);
            return element is null ? null : new UIElementWrapper(element);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Get an element by its runtime ID. UIA offers no direct lookup, so this
    /// walks the control view from the desktop root and matches runtime-ID
    /// sequences (bounded by <see cref="MaxRuntimeIdWalkNodes"/>).
    /// </summary>
    public IUIElement? GetElementByRuntimeId(int[] runtimeId)
    {
        if (_automation is null || runtimeId is null || runtimeId.Length == 0) return null;
        try
        {
            var root = _automation.GetRootElement(); // desktop root element
            if (root is null) return null;

            var walker = _automation.ControlViewWalker;
            var stack = new Stack<IUIAutomationElement>();
            stack.Push(root);
            int visited = 0;

            while (stack.Count > 0 && visited < MaxRuntimeIdWalkNodes)
            {
                var element = stack.Pop();
                visited++;

                if (RuntimeIdMatches(element.GetRuntimeId(), runtimeId))
                    return new UIElementWrapper(element);

                var child = walker.GetFirstChildElement(element);
                while (child is not null)
                {
                    stack.Push(child);
                    child = walker.GetNextSiblingElement(child);
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Check if an element is a password element.</summary>
    /// <remarks>
    /// FIX P2-4: FAILS CLOSED on COM faults. If CurrentIsPassword throws
    /// (stale handle, transient COM fault), treat the element as a password
    /// field and exclude it. This is safer than fail-open which could
    /// expose a password field as a normal editable element.
    /// </remarks>
    public bool IsPasswordElement(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.NativeElement.CurrentIsPassword != 0;
        }
        catch
        {
            // FIX P2-4: fail closed — treat unknown as password/unknown → deny
            return true;
        }
    }

    /// <summary>Get the bounding rectangle of an element.</summary>
    public Rectangle GetBoundingRectangle(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            var rect = wrapper.NativeElement.CurrentBoundingRectangle;
            // tagRECT { left, top, right, bottom } — convert to width/height.
            int width = rect.right - rect.left;
            int height = rect.bottom - rect.top;
            return new Rectangle(rect.left, rect.top, width, height);
        }
        catch
        {
            return Rectangle.Empty;
        }
    }

    /// <summary>Get the control type name of an element.</summary>
    public string GetControlTypeName(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            int controlType = wrapper.NativeElement.CurrentControlType;
            return ControlTypeNames.TryGetValue(controlType, out var name)
                ? name
                : $"Control{controlType}";
        }
        catch
        {
            return "Unknown";
        }
    }

    /// <summary>Get the name of an element.</summary>
    public string GetName(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.NativeElement.CurrentName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Get the automation ID of an element.</summary>
    public string GetAutomationId(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.NativeElement.CurrentAutomationId ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Get the runtime ID of an element as a long.</summary>
    public long GetRuntimeIdAsLong(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.RuntimeIdAsLong;
        }
        catch
        {
            // FIX P2-2: Return a unique sentinel (per-wrapper unique value) so
            // failed lookups don't collapse to handle 0 and get silently de-duped.
            // Use a hash of the wrapper's identity to ensure uniqueness.
            return wrapper.GetHashCode();
        }
    }

    /// <summary>Check if an element is offscreen.</summary>
    public bool IsOffscreen(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            return wrapper.NativeElement.CurrentIsOffscreen != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Check if an element supports any interactive pattern
    /// (Invoke, ExpandCollapse, Toggle, Value, SelectionItem).
    /// </summary>
    public bool HasInteractivePatterns(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        try
        {
            int[] patternIds = { InvokePatternId, ExpandCollapsePatternId, TogglePatternId, ValuePatternId, SelectionItemPatternId };
            foreach (int patternId in patternIds)
            {
                if (SupportsPattern(wrapper.NativeElement, patternId))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Get the control-view children of an element.</summary>
    public IReadOnlyList<IUIElement> GetChildren(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        if (_automation is null) return Array.Empty<IUIElement>();
        try
        {
            var children = new List<IUIElement>();
            var walker = _automation.ControlViewWalker;
            var child = walker.GetFirstChildElement(wrapper.NativeElement);
            int guard = 0;
            while (child is not null && guard < MaxRuntimeIdWalkNodes)
            {
                children.Add(new UIElementWrapper(child));
                child = walker.GetNextSiblingElement(child);
                guard++;
            }
            return children;
        }
        catch
        {
            return Array.Empty<IUIElement>();
        }
    }

    /// <summary>Try to get the value of an element (via the Value pattern). 
    /// FIX P2-7: Releases the pattern RCW after use.</summary>
    public string? TryGetValue(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));
        if (IsPasswordElement(element))
            throw new InvalidOperationException("Cannot read value from password element");
        try
        {
            // FIX P2-7: Release the pattern RCW after use
            var pattern = wrapper.NativeElement.GetCurrentPattern(ValuePatternId) as IUIAutomationValuePattern;
            try
            {
                return pattern?.CurrentValue;
            }
            finally
            {
                if (pattern is not null)
                    Marshal.ReleaseComObject(pattern);
            }
        }
        catch
        {
            return null;
        }
    }

    // ===== helpers =====

    /// <summary>
    /// Check if an element supports a given pattern.
    /// FIX P2-7: Releases the pattern RCW after use.
    /// </summary>
    private static bool SupportsPattern(IUIAutomationElement element, int patternId)
    {
        var pattern = element.GetCurrentPattern(patternId);
        try
        {
            return pattern is not null;
        }
        finally
        {
            // FIX P2-7: Release the pattern RCW
            if (pattern is not null)
                Marshal.ReleaseComObject(pattern);
        }
    }

    private static bool RuntimeIdMatches(int[]? actual, int[] expected)
    {
        if (actual is null || actual.Length != expected.Length) return false;
        for (int i = 0; i < expected.Length; i++)
            if (actual[i] != expected[i]) return false;
        return true;
    }

    #region Nested types

    /// <summary>Wraps a native UIA element as an <see cref="IUIElement"/>.</summary>
    private sealed class UIElementWrapper : IUIElement
    {
        private long? _runtimeIdCache;

        public IUIAutomationElement NativeElement { get; }

        /// <summary>Stable identity for this element (its runtime ID), used for
        /// de-duplication during tree walks.</summary>
        public object NativeHandle => RuntimeIdAsLong;

        public long RuntimeIdAsLong
        {
            get
            {
                if (_runtimeIdCache.HasValue) return _runtimeIdCache.Value;
                long combined = 0;
                try
                {
                    int[] id = NativeElement.GetRuntimeId();
                    if (id is { Length: >= 2 })
                        combined = ((long)(uint)id[0] << 32) | (uint)id[1];
                }
                catch
                {
                    // FIX P2-2: On failure, return a unique sentinel based on the
                    // NativeElement's identity to prevent de-duplication collision.
                    // We use the hash of the COM object pointer as a unique identifier.
                    combined = Marshal.GetIUnknownForObject(NativeElement).ToInt64() ^ long.MinValue;
                }
                _runtimeIdCache = combined;
                return combined;
            }
        }

        public UIElementWrapper(IUIAutomationElement element)
        {
            NativeElement = element;
        }
    }

    #endregion
}