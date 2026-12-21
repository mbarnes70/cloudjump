using System.Reflection;
using CloudJump.Uia;
using Xunit;

namespace CloudJump.Input.Tests;

/// <summary>Regression coverage for RealUIAPatternDriver's native-element seam.
/// The P2-41 UIA rewrite changed the adapter's element shape (public
/// NativeElement property; NativeHandle is now a boxed runtime-id long), which
/// silently broke the driver's field-only reflection seam — every driver call
/// then failed (Supports() swallowed the miss and returned false), and the
/// Phase-2 live drive caught it. These tests pin BOTH seam shapes: the current
/// one (public NativeElement property wins) and the legacy one (private
/// '_element' field on the NativeHandle object).
///
/// The typed COM calls themselves live in CloudJump.Uia's UiaNativeBridge —
/// 'dynamic' late-binding cannot reach them (the RCW exposes only
/// IDynamicInterfaceCastable and UIA COM offers no IDispatch); the bridge is
/// verified end-to-end by the LiveCheck live drive.</summary>
public class RealUIAPatternDriverSeamTests
{
    /// <summary>Mimics the post-rewrite UIElementWrapper: a public NativeElement
    /// property; NativeHandle is a boxed long (no '_element' field anywhere).</summary>
    public sealed class WrapperLikeElement : IUIElement
    {
        public object NativeElement { get; } = new();
        public object NativeHandle => 42L;
    }

    /// <summary>Mimics the pre-rewrite handle shape: a NativeHandle object
    /// carrying the native element in a private '_element' field.</summary>
    public sealed class LegacyHandle
    {
        private readonly object _element = new();
        public object TheElement => _element;
    }

    public sealed class LegacyElement : IUIElement
    {
        public LegacyHandle Handle { get; } = new();
        public object NativeHandle => Handle;
    }

    private static object InvokeSeam(IUIElement element)
    {
        Type seam = typeof(RealUIAPatternDriver).GetNestedType("FieldHandleField", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("FieldHandleField seam type not found");
        MethodInfo get = seam.GetMethod("GetNativeElement")
            ?? throw new InvalidOperationException("GetNativeElement not found");
        object instance = Activator.CreateInstance(seam, nonPublic: true)!;
        return get.Invoke(instance, new object[] { element })
            ?? throw new InvalidOperationException("seam returned null");
    }

    [Fact]
    public void GetNativeElement_PrefersPublicNativeElementProperty()
    {
        var element = new WrapperLikeElement();
        Assert.Same(element.NativeElement, InvokeSeam(element));
    }

    [Fact]
    public void GetNativeElement_FallsBackToLegacyElementField()
    {
        var element = new LegacyElement();
        Assert.Same(element.Handle.TheElement, InvokeSeam(element));
    }
}