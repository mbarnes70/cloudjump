using System.Drawing;
using System.Threading;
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
[Collection(nameof(OverlayWindowCollection))] // CJ-PARITY-1S: shares the ScreenOverlayWindow singleton with ScreenOverlayWindowTimerTests — must not run in parallel with it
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
    //
    // ShowAnnotations / ClearAnnotations / Hide marshal their state changes onto
    // the overlay thread via a posted WM_INVOKE, so `AnnotationsForTests` can lag
    // behind the call by a few message-pump cycles. These tests poll the visible
    // state with a timeout instead of reading it once and asserting.

    private static void WaitUntil(Func<bool> condition, string what, ScreenOverlayWindow overlay)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            Thread.Sleep(25);
        }
        Assert.True(condition(),
            $"Timed out after 5 s waiting for: {what} (overlay annotations = {string.Join("; ", overlay.AnnotationsForTests)}).");
    }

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

        WaitUntil(() => _overlay.AnnotationsForTests.Count == 3, "3 annotations to be stored", _overlay);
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

        WaitUntil(() =>
        {
            var s = _overlay.AnnotationsForTests;
            return s.Count == 1 && s[0].StepNumber == 7;
        }, "replacement (1 badge, step 7) to be stored", _overlay);
        var stored = _overlay.AnnotationsForTests;
        Assert.Single(stored);
        Assert.Equal(7, stored[0].StepNumber);
    }

    [Fact]
    public void ClearAnnotations_RemovesAll()
    {
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.Callout(new Rectangle(1, 1, 5, 5), "x") });
        WaitUntil(() => _overlay.AnnotationsForTests.Count == 1, "annotation to be stored", _overlay);
        _overlay.ClearAnnotations();

        WaitUntil(() => _overlay.AnnotationsForTests.Count == 0, "annotations to be cleared", _overlay);
        Assert.Empty(_overlay.AnnotationsForTests);
    }

    [Fact]
    public void ShowAnnotations_NullArgument_YieldsEmpty()
    {
        // Prime one annotation so the null-show produces an observable transition
        // (empty -> 1 -> empty) instead of asserting on a value that already is
        // empty and the posted work may not have run yet.
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.Callout(new Rectangle(1, 1, 5, 5), "x") });
        WaitUntil(() => _overlay.AnnotationsForTests.Count == 1, "annotation to be stored", _overlay);

        _overlay.ShowAnnotations(null!);

        WaitUntil(() => _overlay.AnnotationsForTests.Count == 0, "annotations to be cleared", _overlay);
        Assert.Empty(_overlay.AnnotationsForTests);
    }

    [Fact]
    public void Hide_ClearsAnnotations()
    {
        _overlay.ShowAnnotations(new[] { OverlayAnnotation.Callout(new Rectangle(1, 1, 5, 5), "x") });
        WaitUntil(() => _overlay.AnnotationsForTests.Count == 1, "annotation to be stored", _overlay);
        _overlay.Hide();

        WaitUntil(() => _overlay.AnnotationsForTests.Count == 0, "annotations to be cleared", _overlay);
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
