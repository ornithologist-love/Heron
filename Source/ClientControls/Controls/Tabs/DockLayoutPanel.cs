using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Heron.ClientControls.Tabs;

/// <summary>Arranges every pane as a direct child. Split changes do not reparent surviving panes.</summary>
public sealed class DockLayoutPanel : Panel
{
    private readonly Dictionary<string, Control> _panes = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ID, int Index), SplitHandle> _handles = new();
    private DockNode? _layout;

    public event Action<string, int, double>? SplitResized;
    public event Action? SplitResizeCompleted;

    public void RemoveObsoletePanes(IReadOnlySet<string> keep)
    {
        foreach (var id in _panes.Keys.Where(id => !keep.Contains(id)).ToArray())
        {
            Children.Remove(_panes[id]);
            _panes.Remove(id);
        }
    }

    public void SetLayout(DockNode layout, Func<DockLeaf, Control> renderPane)
    {
        _layout = layout;
        var handles = new HashSet<(string, int)>();
        void Visit(DockNode node)
        {
            if (node is DockLeaf leaf)
            {
                if (_panes.ContainsKey(leaf.Id)) return;
                var pane = renderPane(leaf);
                Children.Add(pane);
                _panes.Add(leaf.Id, pane);
                return;
            }
            if (node is not DockSplit split) return;
            for (var i = 0; i < split.Children.Count; i++)
            {
                Visit(split.Children[i]);
                if (i == split.Children.Count - 1) continue;
                var key = (split.Id, i);
                handles.Add(key);
                if (_handles.ContainsKey(key)) continue;
                var handle = new SplitHandle(this, split.Id, i, split.Horizontal);
                Children.Add(handle);
                _handles.Add(key, handle);
            }
        }
        Visit(layout);
        foreach (var key in _handles.Keys.Where(key => !handles.Contains(key)).ToArray())
        {
            Children.Remove(_handles[key]);
            _handles.Remove(key);
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_layout == null) return default;
        if (double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height))
            LayoutNode(_layout, new Rect(availableSize), arrange: false);
        else
            foreach (var child in Children) child.Measure(availableSize);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_layout != null) LayoutNode(_layout, new Rect(finalSize), arrange: true);
        return finalSize;
    }

    private void LayoutNode(DockNode node, Rect bounds, bool arrange)
    {
        if (node is DockLeaf leaf)
        {
            var pane = _panes[leaf.Id];
            if (arrange) pane.Arrange(bounds);
            else pane.Measure(bounds.Size);
            return;
        }
        if (node is not DockSplit { Children.Count: > 0 } split) return;
        var count = split.Children.Count;
        var length = split.Horizontal ? bounds.Width : bounds.Height;
        var gap = count > 1 ? Math.Min(DockDropOverlay.SplitterSize, length / (count - 1)) : 0;
        var content = Math.Max(0, length - (count - 1) * gap);
        var sizes = Enumerable.Range(0, count).Select(i =>
            i < split.Sizes.Count && double.IsFinite(split.Sizes[i]) && split.Sizes[i] > 0 ? split.Sizes[i] : 1d / count).ToArray();
        var total = sizes.Sum();
        var offset = 0d;
        Rect Slice(double size) => split.Horizontal
            ? new Rect(bounds.X + offset, bounds.Y, size, bounds.Height)
            : new Rect(bounds.X, bounds.Y + offset, bounds.Width, size);
        for (var i = 0; i < count; i++)
        {
            var size = i == count - 1 ? Math.Max(0, length - offset) : content * sizes[i] / total;
            LayoutNode(split.Children[i], Slice(size), arrange);
            offset += size;
            if (i == count - 1) continue;
            var handle = _handles[(split.Id, i)];
            if (arrange)
            {
                handle.ContentLength = content;
                handle.Arrange(Slice(gap));
            }
            else handle.Measure(Slice(gap).Size);
            offset += gap;
        }
    }

    private sealed class SplitHandle : Border
    {
        private readonly Border _line;
        private readonly bool _horizontal;
        private Point _last;
        private bool _dragging;

        public SplitHandle(DockLayoutPanel owner, string id, int index, bool horizontal)
        {
            _horizontal = horizontal;
            Background = Brushes.Transparent;
            Cursor = new Cursor(horizontal ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
            Focusable = true;
            _line = new Border
            {
                IsHitTestVisible = false,
                Width = horizontal ? 1 : double.NaN,
                Height = horizontal ? double.NaN : 1,
                HorizontalAlignment = horizontal ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
                VerticalAlignment = horizontal ? VerticalAlignment.Stretch : VerticalAlignment.Center,
            };
            _line.Bind(BackgroundProperty, new DynamicResourceExtension("BorderDefaultBrush"));
            Child = _line;

            void ApplyVisual(bool hovered)
            {
                var emphasized = _dragging || hovered;
                if (_horizontal) _line.Width = emphasized ? 2 : 1;
                else _line.Height = emphasized ? 2 : 1;
                _line.Bind(BackgroundProperty, new DynamicResourceExtension(
                    _dragging ? "AccentBrush" : hovered ? "BorderStrongBrush" : "BorderDefaultBrush"));
            }

            PointerEntered += (_, _) => ApplyVisual(true);
            PointerExited += (_, _) => ApplyVisual(false);
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                _last = e.GetPosition(owner);
                _dragging = true;
                ApplyVisual(true);
                e.Pointer.Capture(this);
                e.Handled = true;
            };
            PointerMoved += (_, e) =>
            {
                if (e.Pointer.Captured != this || ContentLength <= 0) return;
                var next = e.GetPosition(owner);
                var delta = next - _last;
                _last = next;
                owner.SplitResized?.Invoke(id, index, (horizontal ? delta.X : delta.Y) / ContentLength);
                e.Handled = true;
            };
            PointerReleased += (_, e) =>
            {
                if (e.Pointer.Captured != this) return;
                _dragging = false;
                ApplyVisual(IsPointerOver);
                e.Pointer.Capture(null);
                e.Handled = true;
            };
            PointerCaptureLost += (_, _) =>
            {
                _dragging = false;
                ApplyVisual(IsPointerOver);
                owner.SplitResizeCompleted?.Invoke();
            };
            KeyDown += (_, e) =>
            {
                var direction = (horizontal, e.Key) switch
                {
                    (true, Key.Left) or (false, Key.Up) => -1,
                    (true, Key.Right) or (false, Key.Down) => 1,
                    _ => 0,
                };
                if (direction == 0 || ContentLength <= 0) return;
                owner.SplitResized?.Invoke(id, index, direction * 10 / ContentLength);
                owner.SplitResizeCompleted?.Invoke();
                e.Handled = true;
            };
        }

        public double ContentLength { get; set; }
    }
}
