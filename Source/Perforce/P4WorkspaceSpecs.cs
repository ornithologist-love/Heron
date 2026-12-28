using System.Globalization;

namespace Heron.Perforce;

/// <summary>P4 client spec 中的单条 View 映射（含排除行 <c>-//...</c>）。</summary>
public sealed record P4ClientViewEntry(string DepotSpec, string ClientSpec, bool IsExclusion)
{
    public static IReadOnlyList<P4ClientViewEntry> Parse(IReadOnlyDictionary<string, string> fields)
    {
        var rawLines = P4StreamSpec.ReadIndexedFields(fields, "View");
        var result = new List<P4ClientViewEntry>(rawLines.Count);
        foreach (var line in rawLines)
        {
            var (left, right) = SplitViewPair(line);
            if (left.Length == 0 || right.Length == 0) continue;
            var isExclusion = left.StartsWith('-');
            var depot = isExclusion ? left[1..] : left;
            result.Add(new P4ClientViewEntry(depot, right, isExclusion));
        }
        return result;
    }

    private static (string Left, string Right) SplitViewPair(string line)
    {
        var tokens = new List<string>(2);
        var i = 0;
        while (i < line.Length && tokens.Count < 2)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            if (line[i] == '"')
            {
                i++;
                var start = i;
                while (i < line.Length && line[i] != '"') i++;
                tokens.Add(line[start..i]);
                if (i < line.Length) i++;
            }
            else
            {
                var start = i;
                while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
                tokens.Add(line[start..i]);
            }
        }
        return tokens.Count == 2 ? (tokens[0], tokens[1]) : ("", "");
    }
}


/// <summary>P4 Stream 结构化定义（等价 <c>p4 stream -o</c>），供分目录拉取/路径规划消费。</summary>
public sealed record P4StreamSpec(
    string Stream,
    string Name,
    string Parent,
    string Type,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Remapped,
    IReadOnlyList<string> Ignored)
{
    public static P4StreamSpec FromFields(string stream, IReadOnlyDictionary<string, string> fields)
    {
        static string Field(IReadOnlyDictionary<string, string> map, string key) =>
            map.TryGetValue(key, out var value) ? value : "";

        return new P4StreamSpec(
            string.IsNullOrWhiteSpace(Field(fields, "Stream")) ? stream : Field(fields, "Stream"),
            Field(fields, "Name"),
            Field(fields, "Parent"),
            Field(fields, "Type"),
            ReadIndexedFields(fields, "Paths"),
            ReadIndexedFields(fields, "Remapped"),
            ReadIndexedFields(fields, "Ignored"));
    }

    internal static IReadOnlyList<string> ReadIndexedFields(IReadOnlyDictionary<string, string> fields, string prefix)
    {
        var entries = new List<(int Index, string Value)>();
        foreach (var pair in fields)
        {
            if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = pair.Key[prefix.Length..];
            if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) continue;
            if (!string.IsNullOrWhiteSpace(pair.Value)) entries.Add((index, pair.Value.Trim()));
        }
        return entries.OrderBy(item => item.Index).Select(item => item.Value).ToArray();
    }
}
