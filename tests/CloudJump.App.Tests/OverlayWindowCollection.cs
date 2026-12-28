using Xunit;

namespace CloudJump.App.Tests;

/// <summary>
/// CJ-PARITY-1S: serialized collection for every test class that touches the
/// process-wide <c>ScreenOverlayWindow</c> singleton.
///
/// Root cause of the CJ-PARITY-1R flake: <see cref="ScreenOverlayWindowTimerTests"/>
/// disposes the shared singleton in its Dispose(), while
/// <see cref="OverlayAnnotationTests"/> ran in parallel (xunit default: separate
/// classes = separate collections). When the timer class disposed the overlay
/// between two annotation calls, the second ShowAnnotations posted its
/// WM_INVOKE onto a dead message-pump thread (hwnd gone), the posted work never
/// ran, and the annotation wait timed out with an empty annotation list —
/// exactly the observed "second ShowAnnotations never lands" failure.
///
/// Both classes must run sequentially against one overlay instance at a time.
/// </summary>
[CollectionDefinition(nameof(OverlayWindowCollection), DisableParallelization = true)]
public sealed class OverlayWindowCollection;
