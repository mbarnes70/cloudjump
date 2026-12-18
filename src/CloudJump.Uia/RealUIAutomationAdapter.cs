using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;

namespace CloudJump.Uia;

/// <summary>
/// Real UIA COM adapter — wraps UIAutomationClient COM for .NET 10 on Windows.
/// Uses late-bound COM interop to avoid compile-time Windows references.
/// </summary>
internal sealed class RealUIAutomationAdapter : IUIAutomationAdapter
{
    private readonly dynamic _automation;
    private readonly dynamic _controlViewWalker;

    // Control type name mapping
    private static readonly Dictionary<int, string> ControlTypeNames = new()
    {
        { 50000, "Button" },
        { 50001, "Calendar" },
        { 50002, "CheckBox" },
        { 50003, "ComboBox" },
        { 50004, "Edit" },
        { 50005, "Hyperlink" },
        { 50006, "Image" },
        { 50007, "Item" },
        { 50008, "Menu" },
        { 50009, "MenuBar" },
        { 50010, "Pane" },
        { 50011, "ProgressBar" },
        { 50012, "RadioButton" },
        { 50013, "ScrollBar" },
        { 50014, "ScrollView" },
        { 50015, "Separator" },
        { 50016, "Slider" },
        { 50017, "SpinButton" },
        { 50018, "Tab" },
        { 50019, "TabItem" },
        { 50020, "Thumb" },
        { 50021, "TitleBar" },
        { 50022, "ToolBar" },
        { 50023, "ToolTip" },
        { 50024, "Tree" },
        { 50025, "TreeItem" },
        { 50026, "Window" }
    };

    // Pattern property IDs (as arrays for COM)
    private static readonly object InvokePattern = new[] { 1 };
    private static readonly object ExpandCollapsePattern = new[] { 2 };
    private static readonly object TogglePattern = new[] { 3 };
    private static readonly object ValuePattern = new[] { 4 };
    private static readonly object SelectionItemPattern = new[] { 5 };

    // Automation property IDs
    private static readonly object AutomationIdProperty = new[] { 30012 };
    private static readonly object NameProperty = new[] { 30090 };
    private static readonly object ControlTypeProperty = new[] { 30010 };
    private static readonly object BoundingRectangleProperty = new[] { 30011 };
    private static readonly object OffscreenProperty = new[] { 30016 };
    private static readonly object RuntimeIdProperty = new[] { 30023 };
    private static readonly object IsPasswordProperty = new[] { 30099 };

    public RealUIAutomationAdapter()
    {
        // Load UIAutomationClient via reflection
        var uiAutomationClient = Assembly.Load("UIAutomationClient");
        var cuiAutomationType = uiAutomationClient.GetType("UIAutomationClient.CUIAutomation") 
            ?? throw new TypeLoadException("UIAutomationClient.CUIAutomation type not found");

        _automation = Activator.CreateInstance(cuiAutomationType) 
            ?? throw new InvalidOperationException("Failed to create CUIAutomation instance");
        _controlViewWalker = _automation.CreateControlViewWalker();
    }

    public IUIElement? GetRootElement(IntPtr windowHandle)
    {
        try
        {
            var hwnd = windowHandle;
            var element = _automation.ElementFromHandle(hwnd);
            return element == null ? null : new UIElementWrapper(element);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public IUIElement? GetElementByRuntimeId(int[] runtimeId)
    {
        try
        {
            var desktop = _automation.get_DesktopElement();
            var element = desktop.FindFirstByRuntimeId(0, runtimeId);
            return element == null ? null : new UIElementWrapper(element);
        }
        catch
        {
            return null;
        }
    }

    public bool IsPasswordElement(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        try
        {
            var isPassword = wrapper.NativeElement.GetPropertyValue(IsPasswordProperty);
            return isPassword == true;
        }
        catch
        {
            return false;
        }
    }

    public Rectangle GetBoundingRectangle(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var rect = wrapper.NativeElement.GetPropertyValue(BoundingRectangleProperty);
        if (rect == null)
            return Rectangle.Empty;

        double[] bounds = rect;
        return new Rectangle(
            (int)bounds[0], (int)bounds[1],
            (int)bounds[2], (int)bounds[3]
        );
    }

    public string GetControlTypeName(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var ctrlType = wrapper.NativeElement.GetPropertyValue(ControlTypeProperty);
        var typeInt = ctrlType switch
        {
            int i => i,
            long l => (int)l,
            _ => 0
        };

        return ControlTypeNames.TryGetValue(typeInt, out var name) 
            ? name 
            : $"Control{typeInt}";
    }

    public string GetName(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var name = wrapper.NativeElement.GetPropertyValue(NameProperty);
        return name ?? string.Empty;
    }

    public string GetAutomationId(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var id = wrapper.NativeElement.GetPropertyValue(AutomationIdProperty);
        return id ?? string.Empty;
    }

    public long GetRuntimeIdAsLong(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var idArray = wrapper.NativeElement.GetPropertyValue(RuntimeIdProperty);
        if (idArray is not object[] arr || arr.Length < 2) return 0;

        // Handle both int[] and object[] arrays
        if (arr[0] is int i0 && arr[1] is int i1)
        {
            return ((long)(uint)i0 << 32) | ((uint)i1);
        }
        if (arr[0] is long l0 && arr[1] is long l1)
        {
            return (l0 << 32) | (l1 & 0xFFFFFFFF);
        }
        
        return 0;
    }

    public bool IsOffscreen(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var offScreen = wrapper.NativeElement.GetPropertyValue(OffscreenProperty);
        return offScreen == true;
    }

    public bool HasInteractivePatterns(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var native = wrapper.NativeElement;

        // Check for InvokePattern
        if (native.GetCurrentPattern(InvokePattern) != null) return true;
        
        // Check for ExpandCollapsePattern
        if (native.GetCurrentPattern(ExpandCollapsePattern) != null) return true;
        
        // Check for TogglePattern
        if (native.GetCurrentPattern(TogglePattern) != null) return true;
        
        // Check for ValuePattern
        if (native.GetCurrentPattern(ValuePattern) != null) return true;
        
        // Check for SelectionItemPattern
        if (native.GetCurrentPattern(SelectionItemPattern) != null) return true;

        return false;
    }

    public IReadOnlyList<IUIElement> GetChildren(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        var children = _controlViewWalker.GetChildren(wrapper.NativeElement);
        return ((IEnumerable<object>)children).Select(c => new UIElementWrapper((dynamic)c)).ToArray();
    }

    public string? TryGetValue(IUIElement element)
    {
        if (element is not UIElementWrapper wrapper)
            throw new ArgumentException("Invalid element type", nameof(element));

        // If password element, throw (we should never get here if password exclusion works)
        if (IsPasswordElement(element))
        {
            throw new InvalidOperationException("Cannot read value from password element");
        }

        var valuePattern = wrapper.NativeElement.GetCurrentPattern(ValuePattern);
        if (valuePattern == null) return null;

        return valuePattern.Current.Value;
    }

    #region Nested types

    private sealed class UIElementWrapper : IUIElement
    {
        public dynamic NativeElement { get; }
        public object NativeHandle { get; }

        public UIElementWrapper(dynamic element)
        {
            NativeElement = element;
            NativeHandle = new ElementHandle(element);
        }
    }

    private sealed class ElementHandle
    {
        private readonly dynamic _element;

        public ElementHandle(dynamic element)
        {
            _element = element;
        }

        public override bool Equals(object? obj)
        {
            try
            {
                return obj is ElementHandle handle && _element == handle._element;
            }
            catch
            {
                return false;
            }
        }

        public override int GetHashCode()
        {
            try
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_element);
            }
            catch
            {
                return 0;
            }
        }
    }

    #endregion
}