using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Media;

namespace Heron.ClientControls.Text;

/// <summary>Converts a small, static SVG subset to Avalonia vector drawing. Never resolves external content.</summary>
public static class MarkdownSvg
{
    public static DrawingImage? Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024
            });
            var root = XDocument.Load(reader).Root;
            const string svgNamespace = "http://www.w3.org/2000/svg";
            if (root is null || root.Name.LocalName != "svg" || root.Name.NamespaceName is not ("" or svgNamespace)) return null;
            var bounds = root.Attribute("viewBox") is { } viewBox
                ? ParseViewBox(viewBox.Value)
                : new Rect(0, 0, Number(root, "width", 0), Number(root, "height", 0));
            if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Width > 4096 || bounds.Height > 4096) return null;
            var drawing = new DrawingGroup { ClipGeometry = new RectangleGeometry(bounds) };
            drawing.Children.Add(new GeometryDrawing { Brush = Brushes.Transparent, Geometry = new RectangleGeometry(bounds) });
            var remaining = 512;
            Add(root, drawing, Brushes.Black, null, 1, 0);
            if (drawing.Children.Count == 1) return null;
            return new DrawingImage { Drawing = new DrawingGroup
            {
                Transform = new TranslateTransform(-bounds.X, -bounds.Y), Children = { drawing }
            } };

            void Add(XElement element, DrawingGroup group, IBrush? inheritedFill, IBrush? inheritedStroke, double inheritedWidth, int depth)
            {
                if (remaining-- <= 0 || depth > 24 || element.Name.Namespace != root.Name.Namespace ||
                    element.Attributes().Any(a => !a.IsNamespaceDeclaration && (a.Name.Namespace != XNamespace.None ||
                        !Allowed(a.Name.LocalName, element.Name.LocalName)))) throw new FormatException("Unsupported SVG content.");
                var fill = Paint(element, "fill", inheritedFill);
                var stroke = Paint(element, "stroke", inheritedStroke);
                var width = NonNegative(element, "stroke-width", inheritedWidth);
                switch (element.Name.LocalName)
                {
                    case "svg" when depth == 0:
                    case "g":
                        foreach (var child in element.Elements()) Add(child, group, fill, stroke, width, depth + 1);
                        return;
                    case "title":
                    case "desc":
                        if (element.HasElements) throw new FormatException("Unsupported SVG description.");
                        return;
                }
                if (element.HasElements) throw new FormatException("Unsupported SVG shape children.");
                Geometry geometry = element.Name.LocalName switch
                {
                    "path" => PathGeometry(element.Attribute("d")?.Value),
                    "rect" => new RectangleGeometry(new Rect(Number(element, "x", 0), Number(element, "y", 0),
                        NonNegative(element, "width", 0), NonNegative(element, "height", 0))),
                    "circle" => Ellipse(element, NonNegative(element, "r", 0), NonNegative(element, "r", 0)),
                    "ellipse" => Ellipse(element, NonNegative(element, "rx", 0), NonNegative(element, "ry", 0)),
                    "line" => new LineGeometry(new Point(Number(element, "x1", 0), Number(element, "y1", 0)),
                        new Point(Number(element, "x2", 0), Number(element, "y2", 0))),
                    _ => throw new FormatException("Unsupported SVG shape.")
                };
                group.Children.Add(new GeometryDrawing { Geometry = geometry, Brush = element.Name.LocalName == "line" ? null : fill,
                    Pen = stroke is null || width <= 0 ? null : new Pen(stroke, width) });
            }
        }
        catch (Exception error) when (error is XmlException or FormatException or ArgumentException or InvalidOperationException or IOException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    private static bool Allowed(string name, string element) => name is "fill" or "stroke" or "stroke-width" ||
        (element, name) is ("svg", "viewBox" or "width" or "height" or "version") or ("path", "d") or
        ("rect", "x" or "y" or "width" or "height") or ("circle", "cx" or "cy" or "r") or
        ("ellipse", "cx" or "cy" or "rx" or "ry") or ("line", "x1" or "y1" or "x2" or "y2");

    private static Rect ParseViewBox(string value)
    {
        var parts = value.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4) throw new FormatException("Invalid SVG viewBox.");
        return new Rect(ParseNumber(parts[0]), ParseNumber(parts[1]), ParseNumber(parts[2]), ParseNumber(parts[3]));
    }

    private static Geometry Ellipse(XElement element, double rx, double ry) => new EllipseGeometry(new Rect(
        Number(element, "cx", 0) - rx, Number(element, "cy", 0) - ry, rx * 2, ry * 2));

    private static double Number(XElement element, string name, double fallback) =>
        element.Attribute(name) is { } attr ? ParseNumber(attr.Value) : fallback;

    private static double NonNegative(XElement element, string name, double fallback) =>
        Number(element, name, fallback) is var number && number >= 0 ? number : throw new FormatException("Invalid SVG dimension.");

    private static Geometry PathGeometry(string? data)
    {
        if (data is not { Length: > 0 and <= 16384 }) throw new FormatException("Invalid SVG path.");
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(data,
                     @"[-+]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][-+]?[0-9]+)?"))
            _ = ParseNumber(match.Value);
        return StreamGeometry.Parse(data);
    }

    private static double ParseNumber(string value)
    {
        var number = double.Parse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(number) && Math.Abs(number) <= 65536 ? number : throw new FormatException("Invalid SVG dimension.");
    }

    private static IBrush? Paint(XElement element, string name, IBrush? fallback)
    {
        if (element.Attribute(name) is not { } attr) return fallback;
        var value = attr.Value.Trim();
        if (value.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        if (value.StartsWith('#') && value.Length is 5 or 9)
        {
            // SVG orders alpha last; Avalonia parses #ARGB / #AARRGGBB.
            var alphaLength = value.Length == 5 ? 1 : 2;
            value = "#" + value[^alphaLength..] + value[1..^alphaLength];
        }
        return new SolidColorBrush(Color.Parse(value));
    }
}
