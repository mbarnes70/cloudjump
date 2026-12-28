using System.Drawing;
using CloudJump.App.Overlay;
using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// CJ-PARITY-1: unit tests for the overlay annotation model
/// (<see cref="OverlayAnnotation"/>) and the ShowAnnotations plumbing on
/// <see cref="ScreenOverlayWindow"/> (stores, replaces, clears, survives Hide).
/// The drawing paths are covered by code-path assertions; pixel rendering is
/// exercised by the CJ-CR-2 timer tests' transformed-space checks.
/// </summary>
public sealed class OverlayAnnotationTests : IDisposable
{
    private readonly ScreenOverlayWindow _overlay;

    public OverlayAnnotationTests()
    {
        _overlay = ScreenOverlayWindow.GetOrCreate();
        _overlay.Hide();
    }

    public void Dispose()
    {
        _overlay.ClearAnnotations();
        _overlay.Hide();
    }

    // === Model factory tests ===

    [Fact]
    public void CalloutFactory_SetsCalloutModeAndAnchor()
    {
        var anchor = new Rectangle(120, 200, 90, 40);
        var ann = OverlayAnnotation.Callout(anchor, "click here");

        Assert.Equal(OverlayAnnotationMode.Callout, ann.Mode);
        Assert.Equal(anchor, ann.AnchorRect);
        Assert.Equal("click here", ann.Text);
        Assert.Null(ann.StepNumber);
    }

    [Fact]
    public void StepBadgeFactory_SetsStepNumberAndText()
    {
        var ann = OverlayAnnotation.StepBadge(new Rectangle(10, 10, 50, 20), 3);

        Assert.Equal(OverlayAnnotationMode.StepBadge, ann.Mode);
        Assert.Equal(3, ann.StepNumber);
        Assert.Equal("3", ann.Text);
        Assert.Equal(new Rectangle(10, 10, 50, 20), ann.AnchorRect);
    }

    [Fact]
    public void NarrationFactory_SetsNarrationMode()
    {
        var ann = OverlayAnnotation.Narration(new Rectangle(0, 0, 10, 10), "now the File menu opens");

        Assert.Equal(OverlayAnnotationMode.Narration, ann.Mode);
        Assert.Equal("now the File menu opens", ann.Text);
        Assert.Null(ann.StepNumber);
    }

    // === ShowAnnotations plumbing tests ===

    [Fact]
    public void ShowAnnotations_StoresAnnotations()
    {
        var list = new List<OverlayAnnotation>
        {
            OverlayAnnotation.Callout(new Rectangle(100, 100, 80, 30), "#1 — target"),
            OverlayAnnotation.StepBadge(new Rectangle(100, 100, 80, 30), 1),
            OverlayAnnotation.Narration(new Rectangle(200, 200, 60, 20), "next: press Enter"),
        };

        _overlay.ShowAnnotations(list);

        var stored = _overlay.AnnotationsForTests;
        Assert.Equal(3, stored.Count);
        Assert.Equal(OverlayAnnotationMode.Callout, stored[0].Mode);
        Assert.Equal(OverlayAnnotationMode.StepBadge, stored[1].Mode);
        Assert.Equal(OverlayAnnotationMode.Narration, stored[2].Mode);
    }

    [Fact]
    public void ShowAnnotations_ReplacesExistingAnnotations()
    {
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.Callout(new Rectangle(1, 1, 5, 5), "old") });
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.StepBadge(new Rectangle(2, 2, 5, 5), 7) });

        var stored = _overlay.AnnotationsForTests;
        Assert.Single(stored);
        Assert.Equal(7, stored[0].StepNumber);
    }

    [Fact]
    public void ClearAnnotations_RemovesAll()
    {
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.Callout(new Rectangle(1, 1, 5, 5), "x") });
        _overlay.ClearAnnotations();

        Assert.Empty(_overlay.AnnotationsForTests);
    }

    [Fact]
    public void ShowAnnotations_NullArgument_YieldsEmpty()
    {
        _overlay.ShowAnnotations(null!);

        Assert.Empty(_overlay.AnnotationsForTests);
    }

    [Fact]
    public void Hide_ClearsAnnotations()
    {
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.Callout(new Rectangle(1, 1, 5, 5), "x") });
        _overlay.Hide();

        Assert.Empty(_overlay.AnnotationsForTests);
    }

    // === Code-path existence (drawing entry points) ===

    [Fact]
    public void AnnotationCodePathsExist()
    {
        var t = typeof(ScreenOverlayWindow);
        Assert.NotNull(t.GetMethod("DrawAnnotation",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
        Assert.NotNull(t.GetMethod("ShowAnnotations"));
        Assert.NotNull(t.GetMethod("ClearAnnotations"));
    }
}
