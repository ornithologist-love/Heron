using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Heron.ClientControls.Graphs;

/// <summary>Read-only dependency canvas. Nodes are native controls, including their normal focus and command routing.</summary>
public sealed class NodeGraphCanvas : GraphViewport
{
    private readonly Canvas _layer = new();
    private readonly List<(GraphEdge Edge, StreamGeometry Curve, Point Start, Point End, bool EnterBottom)> _wires = [];
    private Rect[] _boxes = [];
    private int _hover = -1;
    public int SelectedIndex { get; private set; } = -1;
    /// <summary>Keep a manually positioned viewport when the caller replaces the graph.</summary>
    public bool PreserveViewportOnUpdate
    {
        get => PreserveViewOnExtentChange;
        set => PreserveViewOnExtentChange = value;
    }
    public event Action<int>? SelectionChanged;
    public event Action<int>? NodeActivated;

    public NodeGraphCanvas()
    {
        MinimumZoom = .2;
        Child = _layer;
        GraphClicked += (point, count) =>
        {
            int index = Hit(point);
            SelectNode(index);
            if (count == 2 && index >= 0) NodeActivated?.Invoke(index);
        };
        GraphHovered += point =>
        {
            int index = point is { } p ? Hit(p) : -1;
            if (_hover == index) return;
            _hover = index;
            InvalidateVisual();
        };
    }

    public void SetGraph(IReadOnlyList<Control> nodes, IReadOnlyList<GraphEdge> edges, Size nodeSize)
    {
        _layer.Children.Clear();
        _wires.Clear();
        _hover = SelectedIndex = -1;
        _boxes = LayeredGraphLayout.Arrange(nodes.Count, edges, nodeSize);
        bool Bypass(GraphEdge e) => _boxes[e.To].X <= _boxes[e.From].X
            || _boxes[e.To].X > _boxes[e.From].Right + nodeSize.Width;
        bool hasBypass = edges.Any(e => !e.Conditional && Bypass(e));
        // A return curve bends past both outer ports even when they are at the graph boundary.
        double sideMargin = edges.Any(e => _boxes[e.To].X <= _boxes[e.From].X) ? 48 : 12;
        var offset = new Vector(sideMargin, hasBypass ? 48 : 6);
        var columnFloor = new Dictionary<double, double>();
        double bottom = 0, right = 0;
        for (int i = 0; i < nodes.Count; ++i)
        {
            var box = _boxes[i] = _boxes[i].Translate(offset);
            var node = nodes[i];
            node.Width = box.Width;
            node.Height = box.Height;
            Canvas.SetLeft(node, box.Left);
            Canvas.SetTop(node, box.Top);
            _layer.Children.Add(node);
            columnFloor[box.Left] = Math.Max(columnFloor.GetValueOrDefault(box.Left), box.Bottom);
            right = Math.Max(right, box.Right);
            bottom = Math.Max(bottom, box.Bottom);
        }

        int above = 0, below = 0;
        foreach (var edge in edges)
        {
            var source = _boxes[edge.From];
            var target = _boxes[edge.To];
            // Use bottom ports for failure paths. If a sibling blocks the way, leave
            // via the gap between columns instead of crossing that sibling's card.
            bool under = edge.Conditional && target.Left > source.Right;
            bool exitBottom = under && source.Bottom == columnFloor[source.Left];
            bool enterBottom = under && target.Bottom == columnFloor[target.Left];
            var start = exitBottom ? new Point(source.Center.X, source.Bottom)
                : new Point(source.Right, edge.Conditional ? source.Bottom - 14 : source.Center.Y);
            var end = enterBottom ? new Point(target.Center.X, target.Bottom)
                : new Point(target.Left, edge.Conditional ? target.Bottom - 14 : target.Center.Y);
            double? lane = edge.Conditional ? bottom + 28 + 9 * (below++ % 3)
                : Bypass(edge) ? 8 + 9 * (above++ % 3) : null;
            _wires.Add((edge, GraphConnector.Curve(start, end, lane, exitBottom, enterBottom), start, end, enterBottom));
        }

        _layer.Width = right + sideMargin;
        _layer.Height = bottom + (below > 0 ? 52 : 6);
        if (!PreserveViewportOnUpdate) ResetView();
        InvalidateVisual();
    }

    public void SelectNode(int index, bool center = false)
    {
        SelectedIndex = index >= 0 && index < _boxes.Length ? index : -1;
        if (center && SelectedIndex >= 0) FocusOn(_boxes[SelectedIndex].Center, keepContext: true);
        SelectionChanged?.Invoke(SelectedIndex);
        InvalidateVisual();
    }

    private int Hit(Point point)
    {
        for (int i = 0; i < _boxes.Length; ++i)
            if (_boxes[i].Contains(point)) return i;
        return -1;
    }

    protected override void DrawGraph(DrawingContext context, Rect visible)
    {
        int focus = _hover >= 0 ? _hover : SelectedIndex;
        var accent = GraphBrush("AccentBrush");
        foreach (var (edge, curve, start, end, enterBottom) in _wires)
        {
            if (!visible.Intersects(curve.Bounds.Inflate(12))) continue;
            bool active = focus == edge.From || focus == edge.To;
            var brush = edge.Conditional ? GraphBrush("WarningIconBrush") : active ? accent : GraphBrush("TextSecondaryBrush");
            double thickness = active ? 2.5 : 1.6;
            using var opacity = context.PushOpacity(active ? 1 : focus >= 0 ? .28 : .85);
            context.DrawGeometry(null, new Pen(brush, thickness, edge.Conditional ? DashStyle.Dash : null), curve);
            GraphConnector.Arrow(context, new Pen(brush, thickness), end, enterBottom);
            context.DrawEllipse(brush, null, start, 3.5, 3.5);
            context.DrawEllipse(brush, null, end, 3.5, 3.5);
        }

        if (SelectedIndex >= 0)
        {
            using (context.PushOpacity(.13))
                context.DrawRectangle(accent, null, _boxes[SelectedIndex].Inflate(5), 10, 10);
            context.DrawRectangle(null, new Pen(accent, 2), _boxes[SelectedIndex].Inflate(1), 7, 7);
        }
    }
}
