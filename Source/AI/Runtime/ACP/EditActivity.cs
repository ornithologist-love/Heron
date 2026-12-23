using System.Text.Json;
using System.Text.RegularExpressions;

internal static class EditActivity
{
    private static readonly Regex Hunk = new(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.CultureInvariant);

    internal static string? FromACP(JsonElement content, string cwd) => Summarize(content, entry =>
    {
        if (Text(entry, "type") != "diff" || PathLabel(Text(entry, "path"), cwd) is not { } path) return null;
        var before = Text(entry, "oldText");
        var after = Text(entry, "newText");
        if (before == null && after == null) return $"修改 {path}（未提供差异）";
        var oldLines = Lines(before);
        var newLines = Lines(after);
        var first = 0;
        while (first < oldLines.Length && first < newLines.Length && oldLines[first] == newLines[first]) first++;
        if (before != null && after != null && first == oldLines.Length && first == newLines.Length)
            return $"修改 {path}（行内容未变）";
        var oldEnd = oldLines.Length;
        var newEnd = newLines.Length;
        while (oldEnd > first && newEnd > first && oldLines[oldEnd - 1] == newLines[newEnd - 1]) { oldEnd--; newEnd--; }
        var label = before == null ? "新增" : after == null ? "删除" : "修改";
        return $"{label} {path} · 受影响行：原 {Range(first, oldEnd)} → 新 {Range(first, newEnd)}";
    });

    internal static string? FromCodex(JsonElement changes, string cwd) => Summarize(changes, entry =>
    {
        if (PathLabel(Text(entry, "path"), cwd) is not { } path) return null;
        var kind = entry.TryGetProperty("kind", out var value) ? value : default;
        var action = Text(kind, "type");
        var move = PathLabel(Text(kind, "move_path") ?? Text(kind, "movePath"), cwd);
        var label = move != null ? $"移动 {path} → {move}" : (action switch { "add" => "新增", "delete" => "删除", _ => "修改" }) + " " + path;
        if (Text(entry, "diff") is not { Length: > 0 } diff) return label + "（未提供差异）";
        var added = 0;
        var removed = 0;
        var inHunk = false;
        var hunks = new List<string>();
        foreach (var line in Lines(diff))
        {
            var match = Hunk.Match(line);
            if (match.Success)
            {
                inHunk = true;
                hunks.Add($"原 {match.Groups[1].Value} → 新 {match.Groups[2].Value}");
            }
            else if (inHunk && line.StartsWith('+')) added++;
            else if (inHunk && line.StartsWith('-')) removed++;
        }
        if (hunks.Count > 0)
            return $"{label} · +{added} / -{removed} 行 · {hunks.Count} 处（{string.Join("，", hunks.Take(6))}{(hunks.Count > 6 ? "…" : "")}）";
        // Codex's add/delete operation may carry the entire added/removed file rather than a unified hunk.
        return action is "add" or "delete" ? $"{label} · {Lines(diff).Length} 行" : label + "（未提供可识别的行差异）";
    });

    private static string? Summarize(JsonElement list, Func<JsonElement, string?> format)
    {
        if (list.ValueKind != JsonValueKind.Array) return null;
        var rows = list.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object)
            .Take(20).Select(format).OfType<string>().ToList();
        if (rows.Count == 0) return null;
        if (list.GetArrayLength() > 20) rows.Add("…（仅显示前 20 项）");
        return string.Join("\n", rows);
    }

    private static string[] Lines(string? text) => string.IsNullOrEmpty(text) ? [] :
        text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
    private static string Range(int start, int end) => start == end ? "无" : start + 1 == end ? $"L{end}" : $"L{start + 1}–L{end}";

    private static string? PathLabel(string? path, string cwd)
    {
        if (path is not { Length: > 0 and <= 4096 } || path.Any(char.IsControl)) return null;
        path = path.Replace('\\', '/');
        var root = cwd.Replace('\\', '/').TrimEnd('/') + "/";
        if (path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            path = path[root.Length..];
        if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Contains(".."))
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            return "［工作区外］" + (name.Length <= 256 ? name : "…" + name[^255..]);
        }
        return path.Length <= 256 ? path : "…" + path[^255..];
    }

    private static string? Text(JsonElement value, string field) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(field, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;
}
