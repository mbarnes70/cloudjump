using System.Drawing;

namespace CloudJump.App.Overlay;

/// <summary>
/// CJ-PARITY-1: Annotation mode for overlay display (Skydive parity).
/// Determines how the annotation is rendered in Guide mode vs step guidance.
/// </summary>
public enum OverlayAnnotationMode
{
    /// <summary>Callout text anchored to an element rect (e.g., narration bubble in Guide mode).</summary>
    Callout,
    
    /// <summary>Numbered step badge showing the action ordinal (e.g., "1", "2", "3").</summary>
    StepBadge,
    
    /// <summary>Guide-mode narration bubble next to the target control.</summary>
    Narration,
}

/// <summary>
/// CJ-PARITY-1: Overlay annotation data structure (Skydive parity).
/// Represents a visual annotation to display on the screen overlay,
/// anchored to an element's bounding rectangle.
/// </summary>
public sealed record OverlayAnnotation
{
    /// <summary>Anchor rectangle in physical screen pixels for positioning.</summary>
    public required Rectangle AnchorRect { get; init; }
    
    /// <summary>Text to display in the annotation bubble or badge.</summary>
    public required string Text { get; init; }
    
    /// <summary>Step number for numbered badges (null for non-badge modes).</summary>
    public int? StepNumber { get; init; }
    
    /// <summary>How this annotation should be rendered.</summary>
    public required OverlayAnnotationMode Mode { get; init; }
    
    /// <summary>
    /// Creates a callout annotation anchored to an element rect.
    /// </summary>
    public static OverlayAnnotation Callout(Rectangle anchor, string text) => new()
    {
        AnchorRect = anchor,
        Text = text,
        Mode = OverlayAnnotationMode.Callout,
    };
    
    /// <summary>
    /// Creates a numbered step badge annotation.
    /// </summary>
    public static OverlayAnnotation StepBadge(Rectangle anchor, int stepNumber) => new()
    {
        AnchorRect = anchor,
        Text = stepNumber.ToString(),
        StepNumber = stepNumber,
        Mode = OverlayAnnotationMode.StepBadge,
    };
    
    /// <summary>
    /// Creates a Guide-mode narration bubble annotation.
    /// </summary>
    public static OverlayAnnotation Narration(Rectangle anchor, string text) => new()
    {
        AnchorRect = anchor,
        Text = text,
        Mode = OverlayAnnotationMode.Narration,
    };
}