using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Heron.ClientControls.Graphs;

/// <summary>A clipped, zoomable graph in world coordinates. Host native controls as Child or draw in DrawGraph.</summary>
public class GraphViewport : Decorator
{
    private readonly MatrixTransform _transform = new();
    private readonly Dictionary<string, IBrush> _brushes = [];
    private Rect _extent;
    private Vector _offset;
    private Vector _dragOffset;
    private Point? _dragStart;
    private bool _dragging;
    private int _clickCount;
    private bool _fit = true;
    private bool _initial = true;

    public double ZoomFactor { get; private set; } = 1;
    public double MinimumZoom { get; set; } = .005;
    public double InitialMinimumZoom { get; set; }
    public double MaximumFitZoom { get; set; } = 1;
    public bool RequireZoomModifier { get; set; }
    protected bool PreserveViewOnExtentChange { get; set; }
    public event Action<double>? ZoomChanged;
    public event Action<Point, int>? GraphClicked;
    public event Action<Point?>? GraphHovered;

    public GraphViewport()
    {
        ClipToBounds = true;
        Focusable = true;
        ActualThemeVariantChanged += (_, _) =>
        {
            _brushes.Clear();
            InvalidateVisual();
        };
        SizeChanged += (_, _) => { if (_fit) FitBounds(); };
    }

    protected IBrush GraphBrush(string key)
    {
        if (!_brushes.TryGetValue(key, out var brush))
            _brushes[key] = brush = this.TryFindResource(key, ActualThemeVariant, out var resource)
                && resource is IBrush found ? found : Brushes.Gray;
        return brush;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null) return default;
        Child.Measure(Size.Infinity);
        return new Size(0, Child.DesiredSize.Height + 48);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            var extent = new Rect(child.DesiredSize);
            child.RenderTransformOrigin = RelativePoint.TopLeft;
            child.RenderTransform = _transform;
            child.Arrange(extent);
            if (_extent != extent)
            {
                if (!PreserveViewOnExtentChange) ResetView(extent);
                else
                {
                    _extent = extent;
                    if (_fit) FitBounds();
                    InvalidateVisual();
                }
            }
        }
        return finalSize;
    }

    /// <summary>Start at the leading edge if fitting a wide graph would make the contents unreadable.</summary>
    protected void ResetView(Rect extent)
    {
        _extent = extent;
        ResetView();
    }

    public void ResetView()
    {
        _initial = _fit = true;
        FitBounds();
    }

    public void Fit()
    {
        _initial = false;
        _fit = true;
        FitBounds();
    }

    private void FitBounds()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0 || _extent.Width <= 0 || _extent.Height <= 0) return;
        var margin = Math.Clamp(Math.Min(Bounds.Width, Bounds.Height) * .045, 14, 36);
        double scale = Math.Min((Bounds.Width - margin * 2) / _extent.Width, (Bounds.Height - margin * 2) / _extent.Height);
        scale = Math.Clamp(scale, _initial ? Math.Max(.005, InitialMinimumZoom) : .005, MaximumFitZoom);
        SetView(scale, new Vector(Math.Max(margin, (Bounds.Width - _extent.Width * scale) / 2) - _extent.X * scale,
            Math.Max(margin, (Bounds.Height - _extent.Height * scale) / 2) - _extent.Y * scale));
    }

    protected void FocusOn(Point center, bool keepContext = false)
    {
        _fit = false;
        var scale = Math.Clamp(ZoomFactor, .85, 1.35);
        SetView(scale, new Vector(
            Offset(center.X, _extent.Left, _extent.Width, Bounds.Width),
            Offset(center.Y, _extent.Top, _extent.Height, Bounds.Height)));

        double Offset(double coordinate, double start, double length, double viewport)
        {
            double centered = viewport / 2 - coordinate * scale;
            if (!keepContext) return centered;
            // Keep short axes fully visible. On long axes stop at the outermost card.
            double remaining = viewport - length * scale;
            if (remaining >= 0) return remaining / 2 - start * scale;
            return Math.Clamp(centered + start * scale, remaining - 14, 14) - start * scale;
        }
    }

    private Point World(Point screen) => new((screen.X - _offset.X) / ZoomFactor, (screen.Y - _offset.Y) / ZoomFactor);
    public void ActualSize() => Zoom(1 / ZoomFactor);
    public void Zoom(double factor) => Zoom(factor, new(Bounds.Width / 2, Bounds.Height / 2));

    private void Zoom(double factor, Point pivot)
    {
        var point = World(pivot);
        _fit = false;
        // A full-graph fit may be smaller than the manual minimum. In that case
        // zoom in smoothly from the overview, and never jump on a zoom-out.
        double scale = Math.Clamp(ZoomFactor * factor, Math.Min(ZoomFactor, MinimumZoom), 3);
        if (scale == ZoomFactor) return;
        SetView(scale, new Vector(pivot.X - point.X * scale, pivot.Y - point.Y * scale));
    }

    private void SetView(double scale, Vector offset)
    {
        GraphHovered?.Invoke(null);
        bool changed = ZoomFactor != scale;
        ZoomFactor = scale;
        _offset = offset;
        _transform.Matrix = new Matrix(scale, 0, 0, scale, offset.X, offset.Y);
        if (changed) ZoomChanged?.Invoke(scale);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (RequireZoomModifier && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0) return;
        Zoom(Math.Pow(1.18, e.Delta.Y), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed) return;
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) != null) return;
        Focus();
        _clickCount = e.ClickCount;
        _dragStart = point.Position;
        _dragOffset = _offset;
        _dragging = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_dragStart is not { } start)
        {
            GraphHovered?.Invoke(World(e.GetPosition(this)));
            return;
        }
        Vector delta = e.GetPosition(this) - start;
        if (!_dragging && delta.Length < 4) return;
        _dragging = true;
        _fit = false;
        SetView(ZoomFactor, _dragOffset + delta);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        GraphHovered?.Invoke(null);
        base.OnPointerExited(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragStart == null) return;
        _dragStart = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (!_dragging && e.InitialPressMouseButton == MouseButton.Left)
            GraphClicked?.Invoke(World(e.GetPosition(this)), _clickCount);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _dragStart = null;
        base.OnPointerCaptureLost(e);
    }

    private protected virtual void DrawBackground(DrawingContext context)
    {
        context.FillRectangle(GraphBrush("BgSurfaceSubtleBrush"), new Rect(Bounds.Size));
        double step = 28 * ZoomFactor;
        while (step < 18) step *= 2;
        var dot = GraphBrush("TextDisabledBrush");
        using (context.PushOpacity(.32))
        {
            for (double x = _offset.X % step; x < Bounds.Width; x += step)
                for (double y = _offset.Y % step; y < Bounds.Height; y += step)
                    context.DrawEllipse(dot, null, new(x, y), .85, .85);
        }
    }

    public override void Render(DrawingContext context)
    {
        DrawBackground(context);
        using var transform = context.PushTransform(_transform.Matrix);
        DrawGraph(context, new Rect(World(default), World(new Point(Bounds.Width, Bounds.Height))));
    }

    protected virtual void DrawGraph(DrawingContext context, Rect visible) { }
}
