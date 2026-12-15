using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HeronAI.Facade;

public partial class AiSettingsView
{
    public Func<string, Control?>? ProviderIcon { get; init; }

    private Control? Mark(string id)
    {
        var mark = ProviderIcon?.Invoke(id);
        if (mark == null && id == "deepseek") mark = new PathIcon { Data = AiQuotaFooter.Logo("deepseek") };
        if (mark != null) mark.Width = mark.Height = 16;
        return mark;
    }

    private static TextBlock NameLabel(string title) => new()
    {
        Text = title, FontWeight = FontWeight.SemiBold, FontSize = 14, LineHeight = 22,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static TextBlock Hint(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextSecondaryBrush"));
        return label;
    }

    private static Ellipse Dot(bool active)
    {
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        dot.Bind(Ellipse.FillProperty, new DynamicResourceExtension(active ? "TextSuccessBrush" : "TextSecondaryBrush"));
        return dot;
    }

    private static Border Card(Control child, Thickness padding)
    {
        var card = new Border { Child = child, Padding = padding, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return card;
    }

    private static Control ConnectorMark(string icon)
    {
        const string png = "data:image/png;base64,";
        const string svg = "data:image/svg+xml,";
        Control? mark = null;
        try
        {
            if (icon.StartsWith(png, StringComparison.Ordinal))
            {
                using var stream = new MemoryStream(Convert.FromBase64String(icon[png.Length..]));
                mark = new Image { Source = Bitmap.DecodeToWidth(stream, 48), Width = 22, Height = 22 };
            }
            else if (icon.StartsWith(svg, StringComparison.Ordinal))
            {
                var root = XElement.Parse(Uri.UnescapeDataString(icon[svg.Length..]));
                var data = string.Join(" ", root.Descendants().Where(e => e.Name.LocalName == "path").Select(e => (string?)e.Attribute("d")));
                if (data.Length > 0) mark = new PathIcon { Data = Geometry.Parse(data), Foreground = Brushes.Black, Width = 22, Height = 22 };
            }
        }
        catch (Exception e) when (e is FormatException or ArgumentException or System.Xml.XmlException or InvalidDataException)
        {
            // Use the same unbranded plug as ConnectorsPanelIcon.tsx.
        }
        var tile = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(9), VerticalAlignment = VerticalAlignment.Top };
        if (mark == null)
        {
            var plug = new Avalonia.Controls.Shapes.Path { StrokeThickness = 1.35, StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round, Data = Geometry.Parse("M6 2v3m4-3v3M4 5h8v2a4 4 0 0 1-8 0V5Zm4 6v1a2 2 0 0 0 2 2h3") };
            plug.Bind(Shape.StrokeProperty, new DynamicResourceExtension("TextSecondaryBrush"));
            mark = new Viewbox { Width = 20, Height = 20, Child = new Canvas { Width = 16, Height = 16, Children = { plug } } };
            tile.BorderThickness = new Thickness(1);
            tile.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        }
        else tile.Background = Brushes.White;
        tile.Child = mark;
        return tile;
    }

    private static Grid CardGrid()
    {
        var grid = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        grid.SizeChanged += (_, e) =>
        {
            var columns = Math.Min(grid.Children.Count, Math.Max(1, (int)((e.NewSize.Width + 12) / 272)));
            if (columns == 0 || columns == grid.ColumnDefinitions.Count) return;
            grid.ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", columns)));
            grid.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", (grid.Children.Count + columns - 1) / columns)));
            for (int i = 0; i < grid.Children.Count; i++)
            {
                SetColumn(grid.Children[i], i % columns);
                SetRow(grid.Children[i], i / columns);
            }
        };
        return grid;
    }

    private static Control ConnectorCard(JsonNode group, Control footer)
    {
        var content = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 14 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 11 };
        header.Children.Add(ConnectorMark(Text(group, "icon")));
        var identity = new StackPanel { Spacing = 2 };
        var name = NameLabel(Text(group, "title"));
        name.FontSize = 15;
        identity.Children.Add(name);
        var hint = Hint(Text(group, "zh"));
        hint.MaxLines = 2;
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        identity.Children.Add(hint);
        SetColumn(identity, 1);
        header.Children.Add(identity);
        content.Children.Add(header);
        SetRow(footer, 1);
        content.Children.Add(footer);
        var card = Card(content, new Thickness(14));
        card.MinHeight = 124;
        return card;
    }
}
