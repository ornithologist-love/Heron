using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Heron.ClientControls.Files;

public enum GitGraphEdgePart { Full, Top, Bottom }
public enum GitHistoryRefKind { Local, Remote, Other }
public sealed record GitGraphEdge(int FromLane, int ToLane, GitGraphEdgePart Part, int Color);
public sealed record GitGraphRow(int Lane, int Color, IReadOnlyList<GitGraphEdge> Edges, int Width);
public sealed record GitHistoryRef(string Name, GitHistoryRefKind Kind);

/// <summary>Shared history, optional branch rail and resizable commit details.</summary>
public sealed class GitHistoryPanel : Grid
{
    public const double WideWidth = 690;
    private readonly Control _details;
    private readonly GridSplitter _divider;
    private bool _stacked;

    public GitHistoryPanel(Control history, GridSplitter divider, Control details, Control? branches = null)
    {
        _details = details;
        _divider = divider;
        ClipToBounds = true;
        ColumnDefinitions = new("Auto,*,Auto,296");
        RowDefinitions = new("*,Auto,0");
        ColumnDefinitions[1].MinWidth = 260;
        ColumnDefinitions[3].MinWidth = 155;
        if (branches != null) Children.Add(branches);
        Grid.SetColumn(history, 1);
        Grid.SetColumn(divider, 2);
        Grid.SetColumn(details, 3);
        Children.Add(history);
        Children.Add(divider);
        Children.Add(details);
    }

    public void ShowDetails(bool show, bool stacked = false)
    {
        if (_details.IsVisible == show && _stacked == stacked) return;
        _details.IsVisible = _divider.IsVisible = show;
        if (_stacked != stacked)
        {
            _stacked = stacked;
            GitHistoryLayout.SetSplitterOrientation(_divider, !stacked);
            Grid.SetColumn(_divider, stacked ? 1 : 2);
            Grid.SetColumn(_details, stacked ? 1 : 3);
            Grid.SetRow(_divider, stacked ? 1 : 0);
            Grid.SetRow(_details, stacked ? 2 : 0);
        }
        // Keep the same grid definitions while switching modes. Reset both star
        // tracks together since dragging a splitter can change both weights.
        ColumnDefinitions[1].MinWidth = stacked ? 0 : 260;
        ColumnDefinitions[1].Width = GridLength.Star;
        ColumnDefinitions[3].MinWidth = show && !stacked ? 155 : 0;
        ColumnDefinitions[3].Width = new(show && !stacked ? 296 : 0);
        RowDefinitions[0].Height = GridLength.Star;
        RowDefinitions[2].Height = show && stacked ? new GridLength(.82, GridUnitType.Star) : new GridLength(0);
    }
}

/// <summary>The SourceControl history row, graph and commit detail layout.</summary>
public static class GitHistoryLayout
{
    public static Control CommitRow(GitGraphRow graph, bool head, IEnumerable<GitHistoryRef> references,
        string subject, string author, string date, string tooltip)
    {
        var title = Label(subject, "FgPrimaryBrush", 13, head);
        title.Margin = new Thickness(5, 0);
        var refs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        foreach (var reference in references.Take(2))
        {
            var (fg, bg, border) = reference.Kind switch
            {
                GitHistoryRefKind.Local => ("SuccessFgBrush", "SuccessBgBrush", "SuccessBorderBrush"),
                GitHistoryRefKind.Remote => ("InfoFgBrush", "InfoBgBrush", "InfoBorderBrush"),
                _ => ("WarningFgBrush", "WarningBgBrush", "WarningBorderBrush"),
            };
            var caption = Label(reference.Name, fg, 11);
            caption.MaxWidth = 105;
            var pill = new Border
            {
                Padding = new Thickness(5, 1),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Child = caption,
            };
            pill.Bind(Border.BackgroundProperty, new DynamicResourceExtension(bg));
            pill.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(border));
            refs.Children.Add(pill);
        }
        var name = Label(author, "FgSecondaryBrush", 12);
        var time = Label(date, "FgSecondaryBrush", 12);
        time.Width = 122;
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), Height = 25 };
        Control[] cells = [new GraphCell(graph, head), refs, title, name, time];
        for (var i = 0; i < cells.Length; i++) { Grid.SetColumn(cells[i], i); line.Children.Add(cells[i]); }
        line.SizeChanged += (_, _) =>
        {
            var width = line.Bounds.Width;
            time.IsVisible = width >= 500;
            name.IsVisible = width >= 380;
            name.Width = Math.Clamp(width * .17, 86, 144);
            // StackPanel measures each badge unconstrained along the horizontal axis.
            var count = refs.Children.Count;
            if (count == 0) return;
            var available = Math.Clamp(width * .3, 45, 235) - refs.Spacing * (count - 1);
            foreach (var badge in refs.Children) badge.MaxWidth = available / count;
        };
        ToolTip.SetTip(line, tooltip);
        return line;
    }

    public static Grid Details(Control toolbar, Control files, Control splitter, Control metadata)
    {
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,0.68*") };
        Control[] children = [toolbar, files, splitter, metadata];
        for (var i = 0; i < children.Length; i++) { Grid.SetRow(children[i], i); layout.Children.Add(children[i]); }
        return layout;
    }

    public static TextBlock Label(string text, string brush, double size, bool bold = false)
    {
        var label = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brush));
        return label;
    }

    public static GridSplitter Splitter(bool vertical) => new()
    {
        Classes = { "workspaceSplitter", vertical ? "vertical" : "horizontal" },
        Width = vertical ? 5 : double.NaN, Height = vertical ? double.NaN : 5,
        ResizeDirection = vertical ? GridResizeDirection.Columns : GridResizeDirection.Rows,
        ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        Background = Brushes.Transparent,
    };

    public static void SetSplitterOrientation(GridSplitter splitter, bool vertical)
    {
        splitter.Classes.Set("vertical", vertical);
        splitter.Classes.Set("horizontal", !vertical);
        splitter.Width = vertical ? 5 : double.NaN;
        splitter.Height = vertical ? double.NaN : 5;
        splitter.ResizeDirection = vertical ? GridResizeDirection.Columns : GridResizeDirection.Rows;
    }

    private sealed class GraphCell : Control
    {
        private static readonly uint[] Colors = [0x5FB865, 0xE55765, 0xD6AE58, 0x955AE0, 0x2E9E9E, 0xE07D3C, 0xC94F9C, 0x6C8EBF, 0x8FAD50];
        private static readonly StyledProperty<IBrush?> AccentProperty = AvaloniaProperty.Register<GraphCell, IBrush?>("Accent");
        private readonly GitGraphRow _graph;
        private readonly bool _head;

        static GraphCell() => AffectsRender<GraphCell>(AccentProperty);

        public GraphCell(GitGraphRow graph, bool head)
        {
            _graph = graph;
            _head = head;
            Width = 8 + Math.Max(1, graph.Width) * 14;
            Height = 25;
            this.Bind(AccentProperty, new DynamicResourceExtension("AccentBrush"));
        }

        private IBrush ColorFor(int index) => index == 0 ? GetValue(AccentProperty) ?? Brushes.SeaGreen
            : new SolidColorBrush(Color.FromUInt32(0xff000000 | Colors[(index - 1) % Colors.Length]));

        public override void Render(DrawingContext context)
        {
            static double X(int lane) => 10 + 14 * lane;
            var h = Bounds.Height;
            foreach (var edge in _graph.Edges)
                context.DrawLine(new Pen(ColorFor(edge.Color), 1.6),
                    new(X(edge.FromLane), edge.Part == GitGraphEdgePart.Bottom ? h / 2 : 0),
                    new(X(edge.ToLane), edge.Part == GitGraphEdgePart.Top ? h / 2 : h));
            var fill = ColorFor(_graph.Color);
            var center = new Point(X(_graph.Lane), h / 2);
            context.DrawEllipse(fill, null, center, 3.9, 3.9);
            if (_head) context.DrawEllipse(null, new Pen(fill, 1.25), center, 6, 6);
        }
    }
}
