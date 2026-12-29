using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Heron.ClientControls.Tabs;

/// <summary>Preview layout and hit-testing in the target pane's local coordinate space.</summary>
public sealed class DockDropOverlay : Canvas
{
    public const double SplitterSize = 9;
    private readonly Border _preview = new()
    {
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
        IsHitTestVisible = false, Opacity = 0.92,
    };
    private DockDropZone? _zone;

    public DockDropOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _preview.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentSubtleBrush"));
        _preview.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AccentBrush"));
        Children.Add(_preview);
        IsVisible = false;
    }

    public void ShowZone(DockDropZone zone)
    {
        if (_zone == zone && IsVisible) return;
        _zone = zone;
        IsVisible = true;
        InvalidateArrange();
    }

    public void Hide()
    {
        IsVisible = false;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_zone is { } zone)
            _preview.Arrange(PreviewBounds(finalSize, zone));
        return finalSize;
    }

    public static Rect PreviewBounds(Size pane, DockDropZone zone)
    {
        var halfWidth = Math.Max(0, (pane.Width - SplitterSize) / 2);
        var halfHeight = Math.Max(0, (pane.Height - SplitterSize) / 2);
        var inset = Math.Min(4, Math.Min(pane.Width, pane.Height) / 2);
        return zone switch
        {
            DockDropZone.Left => new Rect(0, 0, halfWidth, pane.Height),
            DockDropZone.Right => new Rect(pane.Width - halfWidth, 0, halfWidth, pane.Height),
            DockDropZone.Up => new Rect(0, 0, pane.Width, halfHeight),
            DockDropZone.Down => new Rect(0, pane.Height - halfHeight, pane.Width, halfHeight),
            _ => new Rect(pane).Deflate(inset),
        };
    }

    public static DockDropZone ZoneAt(Size pane, Point point)
    {
        if (pane.Width <= 0 || pane.Height <= 0) return DockDropZone.Center;
        var x = point.X / pane.Width;
        var y = point.Y / pane.Height;
        if (x < 0.25) return DockDropZone.Left;
        if (x > 0.75) return DockDropZone.Right;
        if (y < 0.25) return DockDropZone.Up;
        if (y > 0.75) return DockDropZone.Down;
        return DockDropZone.Center;
    }
}
