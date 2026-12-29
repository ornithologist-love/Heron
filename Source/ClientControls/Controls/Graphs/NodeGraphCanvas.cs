using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Heron.ClientControls.Graphs;

/// <summary>Read-only dependency canvas. Nodes are native controls, including their normal focus and command routing.</summary>
public sealed class NodeGraphCanvas : GraphViewport
{
    private readonly Canvas _layer = new();
    private readonly List<(GraphEdge Edge, StreamGeometry Path, Point End, bool EnterBottom)> _wires = [];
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
        _boxes = LayeredGraphLayout.Arrange(nodes.Count, edges, nodeSize, columnGap: 40, rowGap: 16);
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

        var crossings = CrossingColumns(edges.Where(e => !e.Conditional && !Bypass(e)));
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
            var path = lane != null && !(exitBottom && enterBottom)
                ? GraphConnector.Curve(start, end, lane, exitBottom, enterBottom)
                : StepPath(start, end, lane, crossings.Contains(source.X));
            _wires.Add((edge, path, end, enterBottom));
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

    // A shared vertical segment is unambiguous for a fork or a join. If unrelated
    // branches overlap in the same gap, separate their paths with diagonals.
    private HashSet<double> CrossingColumns(IEnumerable<GraphEdge> adjacent)
    {
        double Top(GraphEdge e) => Math.Min(_boxes[e.From].Center.Y, _boxes[e.To].Center.Y);
        double Bottom(GraphEdge e) => Math.Max(_boxes[e.From].Center.Y, _boxes[e.To].Center.Y);
        var result = new HashSet<double>();
        foreach (var column in adjacent.GroupBy(e => _boxes[e.From].X))
        {
            double bottom = double.NegativeInfinity;
            int from = -1, to = -1;
            foreach (var edge in column.OrderBy(Top))
            {
                if (Top(edge) > bottom) (from, to) = (edge.From, edge.To);
                if (edge.From != from) from = -1;
                if (edge.To != to) to = -1;
                if (from < 0 && to < 0)
                {
                    result.Add(column.Key);
                    break;
                }
                bottom = Math.Max(bottom, Bottom(edge));
            }
        }
        return result;
    }

    private static StreamGeometry StepPath(Point start, Point end, double? bottomLane, bool crossing)
    {
        var path = new StreamGeometry();
        using var context = path.Open();
        context.BeginFigure(start, false);
        if (bottomLane is { } y)
        {
            context.LineTo(new Point(start.X, y));
            context.LineTo(new Point(end.X, y));
        }
        else if (start.Y != end.Y)
        {
            double inset = crossing ? 8 : (end.X - start.X) / 2;
            context.LineTo(new Point(start.X + inset, start.Y));
            context.LineTo(new Point(end.X - inset, end.Y));
        }
        context.LineTo(end);
        context.EndFigure(false);
        return path;
    }

    private protected override void DrawBackground(DrawingContext context) =>
        context.FillRectangle(GraphBrush("BgContentBrush"), new Rect(Bounds.Size));

    protected override void DrawGraph(DrawingContext context, Rect visible)
    {
        int focus = _hover >= 0 ? _hover : SelectedIndex;
        var accent = GraphBrush("AccentBrush");
        double stroke = Math.Clamp(1 / ZoomFactor, 1, 2);
        DrawEdges(false);
        if (focus >= 0) DrawEdges(true);

        if (SelectedIndex >= 0)
            context.DrawRectangle(null, new Pen(accent, 1.5 * stroke), _boxes[SelectedIndex].Inflate(3), 9, 9);

        // Draw highlighted branches last so a shared segment keeps its emphasis.
        void DrawEdges(bool active)
        {
            double width = active ? stroke * 1.5 : stroke;
            var normal = new Pen(active ? accent : GraphBrush("BorderStrongBrush"), width);
            var conditional = new Pen(GraphBrush("WarningIconBrush"), width, DashStyle.Dash);
            var arrow = new Pen(active ? accent : GraphBrush("NeutralStatusIconBrush"), width);
            var conditionalArrow = new Pen(conditional.Brush, width);
            using var opacity = context.PushOpacity(!active && focus >= 0 ? .75 : 1);
            foreach (var (edge, path, end, enterBottom) in _wires)
            {
                if (active != (focus == edge.From || focus == edge.To) || !visible.Intersects(path.Bounds.Inflate(6))) continue;
                context.DrawGeometry(null, edge.Conditional ? conditional : normal, path);
                var pen = edge.Conditional ? conditionalArrow : arrow;
                var back = enterBottom ? new Vector(0, 4) : new Vector(-4, 0);
                var side = enterBottom ? new Vector(3, 0) : new Vector(0, 3);
                context.DrawLine(pen, end, end + back + side);
                context.DrawLine(pen, end, end + back - side);
            }
        }
    }
}
