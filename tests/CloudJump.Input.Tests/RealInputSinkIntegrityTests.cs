using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using CloudJump.Input;
using Xunit;

namespace CloudJump.Input.Tests;

/// <summary>Regression coverage for the real (non-fake) input sink's process
/// integrity probe. The Phase-4 VM live drive caught QueryIntegrityLevel reading
/// SubAuthorityCount as an Int32 at SID offset 4 (it is a 1-byte field at offset
/// 1), so the sub-authority loop ran far past the SID and raised
/// AccessViolationException on every input dispatch against a real window. No
/// existing test exercised RealInputSink — all input tests used FakeInputSink,
/// which is why the suite stayed green while the live path was dead.</summary>
public class RealInputSinkIntegrityTests
{
    [Fact]
    public void QueryIntegrityLevel_CurrentProcess_ReturnsPlausibleRidWithoutCrashing()
    {
        MethodInfo? method = typeof(RealInputSink).GetMethod(
            "QueryIntegrityLevel", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        long rid = (long)method!.Invoke(null, new object[] { Environment.ProcessId })!;

        // Known integrity RIDs (S-1-16-<rid>): 0 = undetermined, 0x1000 Low,
        // 0x2000 Medium, 0x3000 High, 0x4000 System. Anything else means the
        // SID parse drifted again.
        Assert.True(rid is 0 or 0x1000 or 0x2000 or 0x3000 or 0x4000,
            $"Unexpected integrity RID: 0x{rid:X}");
    }

    [Fact]
    public void IsElevatedWindow_NullWindow_IsFalse()
    {
        var sink = new RealInputSink();
        Assert.False(sink.IsElevatedWindow(IntPtr.Zero));
    }

    [Theory]
    [InlineData(MouseButton.Left, true, 0x0002, 0)]
    [InlineData(MouseButton.Left, false, 0x0004, 0)]
    [InlineData(MouseButton.Right, true, 0x0008, 0)]
    [InlineData(MouseButton.Right, false, 0x0010, 0)]
    [InlineData(MouseButton.Middle, true, 0x0020, 0)]
    [InlineData(MouseButton.Middle, false, 0x0040, 0)]
    public void GetMouseFlagsAndData_ReturnsCorrectWin32Constants(
        MouseButton button, bool isDown, uint expectedFlags, uint expectedMouseData)
    {
        // Arrange & Act: invoke private method via reflection
        MethodInfo? method = typeof(RealInputSink).GetMethod(
            "GetMouseFlagsAndData",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        object? returnValue = method!.Invoke(null, new object[] { button, isDown });
        
        // Use ITuple interface to access tuple elements from boxed value type
        Assert.NotNull(returnValue);
        
        // ITuple is the interface behind ValueTuple indexed access
        ITuple tuple = returnValue as ITuple ?? throw new InvalidCastException("Expected a ValueTuple");
        
        // Assert: verify correct Win32 MOUSEEVENTF flags
        Assert.Equal((object)expectedFlags, tuple[0]);
        Assert.Equal((object)expectedMouseData, tuple[1]);
    }
}