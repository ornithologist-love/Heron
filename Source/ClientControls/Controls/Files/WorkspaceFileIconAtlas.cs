using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Heron.ClientControls.Files;

// The maps and sheets are built together by Tools/BuildFileIcons.mjs.
// File names may be virtual or relative to a workspace. Never query the filesystem.
internal static class FileIconAtlas
{
    internal readonly record struct Tile(int Dark, int Light);

    static readonly Dictionary<string, Tile> Names = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, Tile> Extensions = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<int, Bitmap> Sheets = [];

    static Stream Resource(string name) =>
        typeof(FileIconAtlas).Assembly.GetManifestResourceStream("FileIcons." + name)
        ?? throw new InvalidOperationException("Missing file icon resource: " + name);

    static FileIconAtlas()
    {
        using var reader = new StreamReader(Resource("icons.tsv"));
        while (reader.ReadLine() is { } line)
        {
            // Icon name, extensions, exact filenames, dark and light tile indices.
            var fields = line.Split('\t');
            var tile = new Tile(int.Parse(fields[3]), int.Parse(fields[4]));
            foreach (var extension in fields[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                Extensions.Add(extension, tile);
            foreach (var name in fields[2].Split(',', StringSplitOptions.RemoveEmptyEntries))
                Names.Add(name, tile);
        }
    }

    public static Tile? Find(string path)
    {
        var name = Path.GetFileName(path);
        if (Names.TryGetValue(name, out var tile)) return tile;

        // Prefer the longest matching suffix, e.g. .d.ts before .ts.
        int dot;
        while ((dot = name.IndexOf('.')) >= 0)
        {
            name = name[(dot + 1)..];
            if (Extensions.TryGetValue(name, out tile)) return tile;
        }
        return null;
    }

    public static void Draw(DrawingContext context, Tile tile, bool light, int pixels, Rect bounds)
    {
        int side = pixels switch { <= 16 => 16, <= 20 => 20, <= 24 => 24, <= 32 => 32, _ => 48 };
        if (!Sheets.TryGetValue(side, out var sheet))
        {
            using var stream = Resource(side + ".png");
            Sheets.Add(side, sheet = new Bitmap(stream));
        }
        int index = light ? tile.Light : tile.Dark;
        int pitch = side + 2; // One transparent pixel around each icon.
        var source = new Rect(index % 32 * pitch + 1, index / 32 * pitch + 1, side, side);
        context.DrawImage(sheet, source, bounds);
    }
}
