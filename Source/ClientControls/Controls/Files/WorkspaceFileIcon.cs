using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Media.Imaging;
using FluentIcons.Avalonia;
using Fluent = FluentIcons.Common.Icon;
using IconSize = FluentIcons.Common.IconSize;
using IconVariant = FluentIcons.Common.IconVariant;

namespace Heron.ClientControls.Files;

// Files use the packaged theme. Navigation and the fallback document use
// the same Fluent glyphs as the toolbar, rendered once per DPI and theme.
public sealed class WorkspaceFileIcon : Control
{
    const int Side = 16, Across = 6, Gutter = 1;
    static readonly Dictionary<(int Pixels, bool Light), RenderTargetBitmap> Sheets = [];
    readonly Fluent glyph;
    readonly FileIconAtlas.Tile? file;

    readonly record struct Swatch(string Dark, string Light, bool Filled = false);
    static readonly Dictionary<Fluent, Swatch> Palette = new()
    {
        [Fluent.ChevronRight] = new("#B1B5BC", "#61656B"),
        [Fluent.ChevronDown] = new("#B1B5BC", "#61656B"),
        [Fluent.Folder] = new("#D9AF65", "#A66B12", true),
        [Fluent.FolderOpen] = new("#E9BD75", "#9C610E", true),
        [Fluent.BranchFork] = new("#58D6A4", "#078254"),
        [Fluent.Document] = new("#BDC2CA", "#5F6773"),
    };
    static readonly Dictionary<Fluent, int> Slots = Palette.Keys.Select((icon, i) => (icon, i)).ToDictionary(p => p.icon, p => p.i);

    WorkspaceFileIcon(Fluent icon, FileIconAtlas.Tile? file = null)
    {
        glyph = icon;
        this.file = file;
        Width = Height = Side;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        ActualThemeVariantChanged += static (sender, _) => ((WorkspaceFileIcon)sender!).InvalidateVisual();
    }

    public static WorkspaceFileIcon Chevron(bool closed) => new(closed ? Fluent.ChevronRight : Fluent.ChevronDown);
    public static WorkspaceFileIcon Folder(bool closed) => new(closed ? Fluent.Folder : Fluent.FolderOpen);
    public static WorkspaceFileIcon For(string path, bool module = false) =>
        module ? new(Fluent.BranchFork) : new(Fluent.Document, FileIconAtlas.Find(path));

    static Rect Cell(Fluent icon, int pixels)
    {
        int stride = pixels + 2 * Gutter, index = Slots[icon];
        return new(index % Across * stride + Gutter, index / Across * stride + Gutter, pixels, pixels);
    }

    static RenderTargetBitmap Build(int pixels, bool light)
    {
        int stride = pixels + 2 * Gutter;
        var sheet = new RenderTargetBitmap(new PixelSize(Across * stride, (Palette.Count + Across - 1) / Across * stride));
        using var drawing = sheet.CreateDrawingContext();
        // A transparent sheet needs grayscale antialiasing. LCD text assumes an opaque backdrop.
        using var options = drawing.PushTextOptions(new TextOptions { TextRenderingMode = TextRenderingMode.Antialias });
        foreach (var (icon, color) in Palette)
        {
            var cell = Cell(icon, pixels);
            if (icon is Fluent.ChevronDown or Fluent.ChevronRight) cell = cell.Deflate(Math.Round(pixels / 8d));
            using var image = new FluentImage
            {
                Icon = icon, IconSize = IconSize.Size16,
                FontSize = cell.Width,
                IconVariant = color.Filled ? IconVariant.Filled : IconVariant.Regular,
                Foreground = new SolidColorBrush(Color.Parse(light ? color.Light : color.Dark))
            };
            drawing.DrawImage(image, cell);
        }
        return sheet;
    }

    public override void Render(DrawingContext context)
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var key = (Pixels: Math.Clamp((int)Math.Round(Side * scale), Side, 64), Light: ActualThemeVariant == ThemeVariant.Light);
        if (file is { } tile)
        {
            FileIconAtlas.Draw(context, tile, key.Light, key.Pixels, new Rect(Bounds.Size));
            return;
        }
        if (!Sheets.TryGetValue(key, out var sheet))
            Sheets.Add(key, sheet = Build(key.Pixels, key.Light));
        context.DrawImage(sheet, Cell(glyph, key.Pixels), new Rect(Bounds.Size));
    }
}
