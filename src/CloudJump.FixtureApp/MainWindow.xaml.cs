using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CloudJump.FixtureApp;

/// <summary>
/// The fixture window: a known, stable control tree with explicit
/// AutomationIds for end-to-end background-mode tests (no real user data,
/// no screen dependence). The ONLY behavior is that FixtureSubmit copies
/// FixtureInput's text into FixtureOutput. FixtureStatus stays a fixed
/// "Ready" anchor so tests always know the window initialized.
///
/// D1-REDO additions:
/// - Scrollable region (FixtureScrollArea) with known content positions
///   and a visible position indicator (FixtureScrollPosition).
/// - Draggable target (FixtureDragTarget) on a Canvas (FixtureDragCanvas)
///   with a drop zone (FixtureDropZone) and status display (FixtureDragStatus).
/// </summary>
public partial class MainWindow : Window
{
    public ObservableCollection<ScrollItem> ScrollItems { get; } = new();

    private bool _isDragging;
    private Point _dragStartPoint;
    private Point _dragTargetStartPos;

    public MainWindow()
    {
        InitializeComponent();

        // Populate scroll content with 20 items (2000px total, 100px each)
        var colors = new[]
        {
            Colors.Red, Colors.Orange, Colors.Gold, Colors.Green, Colors.Cyan,
            Colors.Blue, Colors.Indigo, Colors.Violet, Colors.Pink, Colors.Brown,
            Colors.DarkRed, Colors.DarkOrange, Colors.DarkGoldenrod, Colors.DarkGreen, Colors.DarkCyan,
            Colors.DarkBlue, Colors.DarkViolet, Colors.DeepPink, Colors.SaddleBrown, Colors.Teal
        };

        for (int i = 0; i < colors.Length; i++)
        {
            ScrollItems.Add(new ScrollItem
            {
                Label = $"Item {i + 1}",
                Background = new SolidColorBrush(colors[i])
            });
        }

        FixtureScrollViewer.DataContext = this;
    }

    private void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        FixtureOutput.Text = FixtureInput.Text;
    }

    // Scroll handling
    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        FixtureScrollPosition.Text = $"Scroll offset: {e.VerticalOffset:F0}";
    }

    // Drag handling
    private void OnDragTargetMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border border) return;

        _isDragging = true;
        _dragStartPoint = e.GetPosition(FixtureDragCanvas);
        _dragTargetStartPos = new Point(Canvas.GetLeft(border), Canvas.GetTop(border));

        border.CaptureMouse();
        border.Background = new SolidColorBrush(Colors.DarkBlue);
        FixtureDragStatus.Text = $"Drag: started at ({_dragTargetStartPos.X:F0}, {_dragTargetStartPos.Y:F0})";
        e.Handled = true;
    }

    private void OnDragTargetMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || sender is not Border border) return;

        Point currentPos = e.GetPosition(FixtureDragCanvas);
        double deltaX = currentPos.X - _dragStartPoint.X;
        double deltaY = currentPos.Y - _dragStartPoint.Y;

        double newLeft = _dragTargetStartPos.X + deltaX;
        double newTop = _dragTargetStartPos.Y + deltaY;

        // Constrain to canvas bounds (380x200) minus border size (50x50)
        newLeft = Math.Max(0, Math.Min(330, newLeft));
        newTop = Math.Max(0, Math.Min(150, newTop));

        Canvas.SetLeft(border, newLeft);
        Canvas.SetTop(border, newTop);

        FixtureDragStatus.Text = $"Drag: at ({newLeft:F0}, {newTop:F0})";
        e.Handled = true;
    }

    private void OnDragTargetMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging || sender is not Border border) return;

        _isDragging = false;
        border.ReleaseMouseCapture();
        border.Background = new SolidColorBrush(Colors.Blue);

        Point finalPos = new Point(Canvas.GetLeft(border), Canvas.GetTop(border));

        // Check if dropped in drop zone (260,50) to (360,150)
        bool inDropZone = finalPos.X >= 235 && finalPos.X <= 335 &&
                          finalPos.Y >= 25 && finalPos.Y <= 125;

        FixtureDragStatus.Text = inDropZone
            ? $"Drag: DROPPED in zone at ({finalPos.X:F0}, {finalPos.Y:F0})"
            : $"Drag: released at ({finalPos.X:F0}, {finalPos.Y:F0})";

        e.Handled = true;
    }

    private void OnDragTargetMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isDragging || sender is not Border border) return;

        // If mouse leaves while dragging, cancel drag (safety)
        _isDragging = false;
        border.ReleaseMouseCapture();
        border.Background = new SolidColorBrush(Colors.Blue);
        Canvas.SetLeft(border, _dragTargetStartPos.X);
        Canvas.SetTop(border, _dragTargetStartPos.Y);
        FixtureDragStatus.Text = $"Drag: cancelled, reset to ({_dragTargetStartPos.X:F0}, {_dragTargetStartPos.Y:F0})";
        e.Handled = true;
    }
}

public sealed class ScrollItem
{
    public required string Label { get; init; }
    public required Brush Background { get; init; }
}