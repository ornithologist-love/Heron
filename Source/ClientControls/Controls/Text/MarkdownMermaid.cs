using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Mermaider;
using Mermaider.Models;
using Point = Avalonia.Point;

namespace Heron.ClientControls.Text;

/// <summary>Uses Mermaider's graph model and layout, never its generated markup.</summary>
internal static class MarkdownMermaid
{
    internal const int MaxSourceLength = 8_192;
    private static readonly Regex Breaks = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Mermaider.Models.RenderOptions Options = new() { Padding = 12, NodeSpacing = 26, LayerSpacing = 46 };

    internal record Preview(PositionedGraph? Graph, string? Error, bool StateDiagram = false);

    internal static Preview Build(string source)
    {
        if (source.Length > MaxSourceLength) return TooLarge();
        var rows = source.ReplaceLineEndings("\n").Split('\n');
        if (rows.Length > 120 || rows.Any(row => row.Length > 512)) return TooLarge();
        var header = rows.Select(row => row.Trim()).FirstOrDefault(row => row.Length > 0 && !row.StartsWith("%%", StringComparison.Ordinal));
        var kind = header?.Split([' ', '\t', ';'], 2)[0];
        if (kind is not ("graph" or "flowchart" or "stateDiagram" or "stateDiagram-v2"))
            return new(null, ControlText.Get("mermaid.unsupported"));
        if (rows.Any(row => row.TrimEnd().EndsWith("-->", StringComparison.Ordinal) || row.TrimEnd().EndsWith("-.->", StringComparison.Ordinal)))
            return new(null, ControlText.Get("mermaid.missingTarget"));

        // Bound compound nesting before invoking either parser and bound expanded graph size before layout.
        if (rows.Count(row => row.TrimStart().StartsWith("subgraph ", StringComparison.Ordinal) || row.TrimStart().StartsWith("state ", StringComparison.Ordinal) && row.TrimEnd().EndsWith('{')) > 12)
            return TooLarge();
        try
        {
            var graph = MermaidRenderer.Parse(source);
            if (graph.Nodes.Count == 0) return new(null, ControlText.Get("mermaid.noNodes"));
            if (graph.Nodes.Count > 60 || graph.Edges.Count > 100 || graph.Edges.Any(edge => edge.MinLength > 8)) return TooLarge();
            var positioned = MermaidRenderer.LayoutProvider.LayoutFlowchart(graph, Options, null);
            if (!double.IsFinite(positioned.Width) || !double.IsFinite(positioned.Height) ||
                positioned.Width <= 0 || positioned.Height <= 0 || positioned.Width > 12_000 || positioned.Height > 12_000)
                return TooLarge();
            return new(positioned, null, kind.StartsWith("stateDiagram", StringComparison.Ordinal));
        }
        catch (MermaidResourceLimitException) { return TooLarge(); }
        catch (MermaidParseException) { return new(null, ControlText.Get("mermaid.parseFailed")); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or RegexMatchTimeoutException)
        {
            return new(null, ControlText.Get("mermaid.layoutFailed"));
        }
    }

    private static Preview TooLarge() => new(null, ControlText.Get("mermaid.tooLarge"));

    internal sealed class Canvas(Preview preview, FontFamily font, IBrush foreground, IBrush secondary,
        IBrush surface, IBrush groupFill, IBrush line, IBrush accent) : Control
    {
        private readonly PositionedGraph graph = preview.Graph!;

        protected override AutomationPeer OnCreateAutomationPeer() => new DiagramPeer(this);
        private sealed class DiagramPeer(Canvas owner) : ControlAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        }

        protected override Size MeasureOverride(Size availableSize) => new(graph.Width, graph.Height);

        public override void Render(DrawingContext context)
        {
            using var clip = context.PushClip(new Rect(Bounds.Size));
            using var origin = context.PushTransform(Matrix.CreateTranslation(-graph.MinX, 0));
            var outline = new Pen(line, 1);
            var nodeOutline = new Pen(accent, 1);
            foreach (var group in graph.Groups) DrawGroup(group);
            foreach (var edge in graph.Edges)
            {
                if (edge.Style == EdgeStyle.Invisible || edge.Points.Count < 2) continue;
                var pen = new Pen(line, edge.Style == EdgeStyle.Thick ? 2 : 1.25, edge.Style == EdgeStyle.Dotted ? DashStyle.Dash : null);
                for (var i = 1; i < edge.Points.Count; i++)
                    context.DrawLine(pen, ToPoint(edge.Points[i - 1]), ToPoint(edge.Points[i]));
                if (edge.HasArrowEnd) DrawArrow(edge.Points.Reverse());
                if (edge.HasArrowStart) DrawArrow(edge.Points);
            }
            foreach (var node in graph.Nodes)
            {
                var rect = new Rect(node.X, node.Y, node.Width, node.Height);
                var center = rect.Center;
                switch (node.Shape)
                {
                    case NodeShape.Diamond:
                        Polygon(surface, nodeOutline, [new(center.X, rect.Top), new(rect.Right, center.Y), new(center.X, rect.Bottom), new(rect.Left, center.Y)]);
                        break;
                    case NodeShape.Hexagon:
                        var inset = Math.Min(rect.Width / 4, 16);
                        Polygon(surface, nodeOutline, [new(rect.Left + inset, rect.Top), new(rect.Right - inset, rect.Top), new(rect.Right, center.Y),
                            new(rect.Right - inset, rect.Bottom), new(rect.Left + inset, rect.Bottom), new(rect.Left, center.Y)]);
                        break;
                    case NodeShape.StateStart:
                    case NodeShape.StateEnd:
                    case NodeShape.Circle:
                    case NodeShape.DoubleCircle:
                        context.DrawEllipse(node.Shape == NodeShape.StateStart ? accent : surface, nodeOutline, rect);
                        if (node.Shape is NodeShape.StateEnd or NodeShape.DoubleCircle && rect.Width > 8 && rect.Height > 8)
                            context.DrawEllipse(node.Shape == NodeShape.StateEnd ? accent : null, nodeOutline, rect.Deflate(4));
                        break;
                    default:
                        var radius = node.Shape == NodeShape.Stadium ? rect.Height / 2 : node.Shape == NodeShape.Rounded ? 5 : 0;
                        context.DrawRectangle(node.Shape == NodeShape.ForkJoin ? accent : surface, nodeOutline, rect, radius, radius);
                        if (node.Shape == NodeShape.Subroutine && rect.Width > 14)
                        {
                            context.DrawLine(nodeOutline, new(rect.Left + 6, rect.Top), new(rect.Left + 6, rect.Bottom));
                            context.DrawLine(nodeOutline, new(rect.Right - 6, rect.Top), new(rect.Right - 6, rect.Bottom));
                        }
                        break;
                }
                if (node.Shape is NodeShape.StateStart or NodeShape.StateEnd or NodeShape.ForkJoin) continue;
                using (context.PushClip(rect.Deflate(2)))
                    DrawLabel(node.Label, center, foreground, Math.Max(1, rect.Width - (node.Shape == NodeShape.Diamond ? rect.Width * .24 : 12)), 14);
            }
            foreach (var edge in graph.Edges)
                if (edge.Style != EdgeStyle.Invisible && edge.Label is { Length: > 0 } label && edge.LabelPosition is { } point)
                    DrawLabel(label, ToPoint(point), foreground, 210, 12, surface);
            foreach (var note in graph.Notes)
            {
                var bounds = new Rect(note.X, note.Y, note.Width, note.Height);
                context.DrawRectangle(groupFill, outline, bounds);
                DrawLabel(note.Text, bounds.Center, secondary, Math.Max(1, bounds.Width - 12), 12);
            }

            void DrawGroup(PositionedGroup group)
            {
                var bounds = new Rect(group.X, group.Y, group.Width, group.Height);
                context.DrawRectangle(groupFill, outline, bounds);
                DrawLabel(group.Label, new(bounds.Center.X, bounds.Top + 12), secondary, Math.Max(1, bounds.Width - 12), 12);
                foreach (var child in group.Children) DrawGroup(child);
            }

            void DrawArrow(IEnumerable<Mermaider.Models.Point> path)
            {
                using var points = path.GetEnumerator();
                if (!points.MoveNext()) return;
                var tip = ToPoint(points.Current);
                while (points.MoveNext())
                {
                    var previous = ToPoint(points.Current);
                    var vector = new Vector(tip.X - previous.X, tip.Y - previous.Y);
                    if (vector.Length < .1) continue;
                    var unit = vector / vector.Length;
                    var side = new Vector(-unit.Y, unit.X) * 3.5;
                    var basis = tip - unit * 8;
                    Polygon(line, null, [tip, basis + side, basis - side]);
                    return;
                }
            }

            void DrawLabel(string label, Point center, IBrush brush, double maxWidth, double size, IBrush? fill = null)
            {
                if (label.Length == 0) return;
                var text = new FormattedText(Breaks.Replace(label, "\n"), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface(font), size, brush) { MaxTextWidth = maxWidth, TextAlignment = TextAlignment.Center };
                var origin = new Point(center.X - maxWidth / 2, center.Y - text.Height / 2);
                if (fill is not null)
                    context.DrawRectangle(fill, null, new Rect(center.X - text.Width / 2 - 3, origin.Y, text.Width + 6, text.Height));
                context.DrawText(text, origin);
            }

            void Polygon(IBrush fill, IPen? stroke, Point[] points)
            {
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    path.BeginFigure(points[0], true);
                    foreach (var point in points.AsSpan(1)) path.LineTo(point);
                    path.EndFigure(true);
                }
                context.DrawGeometry(fill, stroke, geometry);
            }
        }

        private static Point ToPoint(Mermaider.Models.Point point) => new(point.X, point.Y);
    }
}
