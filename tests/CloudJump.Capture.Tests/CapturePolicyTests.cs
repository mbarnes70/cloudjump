/// <summary>
/// Unit tests for the capture policy skeleton (ICapturePolicy implementations).
/// </summary>
namespace CloudJump.Capture.Tests;

using CloudJump.Capture;
using Xunit;

public sealed class CapturePolicyTests
{
    [Fact]
    public void PermissiveCapturePolicy_AlwaysAllows()
    {
        // Arrange
        var policy = new PermissiveCapturePolicy();

        // Act & Assert
        Assert.True(policy.ShouldCapture("notepad"));
        Assert.True(policy.ShouldCapture("WindowsTerminal"));
        Assert.True(policy.ShouldCapture("chrome"));
        Assert.True(policy.ShouldCapture("any-process"));
        Assert.True(policy.ShouldCapture("")); // empty string
    }

    [Fact]
    public void ExcludeListCapturePolicy_AllowsNonExcluded()
    {
        // Arrange
        var policy = new ExcludeListCapturePolicy(new[] { "WindowsTerminal", "keepass", "1password" });

        // Act & Assert
        Assert.True(policy.ShouldCapture("notepad"));
        Assert.True(policy.ShouldCapture("chrome"));
        Assert.True(policy.ShouldCapture("explorer"));
    }

    [Fact]
    public void ExcludeListCapturePolicy_BlocksExcluded()
    {
        // Arrange
        var policy = new ExcludeListCapturePolicy(new[] { "WindowsTerminal", "keepass", "1password" });

        // Act & Assert
        Assert.False(policy.ShouldCapture("WindowsTerminal"));
        Assert.False(policy.ShouldCapture("keepass"));
        Assert.False(policy.ShouldCapture("1password"));
    }

    [Fact]
    public void ExcludeListCapturePolicy_CaseInsensitive()
    {
        // Arrange
        var policy = new ExcludeListCapturePolicy(new[] { "WindowsTerminal", "KEEPASS" });

        // Act & Assert
        Assert.False(policy.ShouldCapture("windowsterminal"));
        Assert.False(policy.ShouldCapture("WINDOWSTERMINAL"));
        Assert.False(policy.ShouldCapture("Keepass"));
        Assert.False(policy.ShouldCapture("keepass"));
    }

    [Fact]
    public void ExcludeListCapturePolicy_EmptyList_AllowsNonHardRefused()
    {
        // Arrange
        var policy = new ExcludeListCapturePolicy(Array.Empty<string>());

        // Act & Assert
        Assert.True(policy.ShouldCapture("anything"));

        // Hard refusals apply even with an empty exclude list (DESIGN.md §6.1).
        Assert.False(policy.ShouldCapture("WindowsTerminal"));
    }

    [Fact]
    public void CapturePolicyEvaluator_Delegate_Works()
    {
        // Arrange
        CapturePolicyEvaluator evaluator = name => !name.Contains("secret", StringComparison.OrdinalIgnoreCase);

        // Act & Assert
        Assert.True(evaluator("notepad"));
        Assert.False(evaluator("secret-app"));
        Assert.False(evaluator("my-secret-tool"));
    }
}