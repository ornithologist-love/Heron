using System.Text.Json;
using System.Text.RegularExpressions;

internal static class EditActivity
{
    private const int ContextLines = 3;
    private const int MaxMyersEdits = 256;
    private static readonly Regex Hunk = new(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.CultureInvariant);

    internal static string? FromACP(JsonElement content, string cwd, string[]? additionalRoots = null) => Summarize(content, entry =>
    {
        if (Text(entry, "type") != "diff" || PathLabel(Text(entry, "path"), cwd, additionalRoots) is not { } path) return null;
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

    internal static AppliedPatch? FromACPPatch(JsonElement content, string cwd, string[]? additionalRoots = null)
    {
        if (content.ValueKind != JsonValueKind.Array) return null;
        var builder = new AppliedPatchBuilder();
        var addedAny = false;
        foreach (var entry in content.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Take(20))
        {
            if (Text(entry, "type") != "diff" || PathLabel(Text(entry, "path"), cwd, additionalRoots) is not { } path) continue;
            var before = Text(entry, "oldText");
            var after = Text(entry, "newText");
            if (before == null && after == null) continue;
            var oldLines = Lines(before);
            var newLines = Lines(after);
            if (before == null)
            {
                if (newLines.Length == 0) continue;
                builder.Add(path, null, 0, 1, newLines.Select(l => "+" + l));
                addedAny = true;
                continue;
            }
            if (after == null)
            {
                if (oldLines.Length == 0) continue;
                builder.Add(path, null, 1, 0, oldLines.Select(l => "-" + l));
                addedAny = true;
                continue;
            }
            if (AddDiffHunks(builder, path, oldLines, newLines)) addedAny = true;
        }
        return addedAny ? builder.Build() : null;
    }

    internal static string? FromCodex(JsonElement changes, string cwd, string[]? additionalRoots = null) => Summarize(changes, entry =>
    {
        if (PathLabel(Text(entry, "path"), cwd, additionalRoots) is not { } path) return null;
        var kind = entry.TryGetProperty("kind", out var value) ? value : default;
        var action = Text(kind, "type");
        var move = PathLabel(Text(kind, "move_path") ?? Text(kind, "movePath"), cwd, additionalRoots);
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

    internal static AppliedPatch? FromCodexPatch(JsonElement changes, string cwd, string[]? additionalRoots = null)
    {
        if (changes.ValueKind != JsonValueKind.Array) return null;
        var builder = new AppliedPatchBuilder();
        var addedAny = false;
        foreach (var entry in changes.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Take(20))
        {
            if (PathLabel(Text(entry, "path"), cwd, additionalRoots) is not { } path) continue;
            var kind = entry.TryGetProperty("kind", out var value) ? value : default;
            var action = Text(kind, "type");
            var move = PathLabel(Text(kind, "move_path") ?? Text(kind, "movePath"), cwd, additionalRoots);
            var target = move ?? path;
            var from = move == null ? null : path;
            var diff = Text(entry, "diff");
            if (string.IsNullOrEmpty(diff))
            {
                if (from != null) { builder.Add(target, from, 0, 0, []); addedAny = true; }
                continue;
            }
            var rawLines = Lines(diff);
            var hunks = new List<(int OldStart, int NewStart, List<string> Body)>();
            (int OldStart, int NewStart, List<string> Body)? current = null;
            foreach (var line in rawLines)
            {
                var match = Hunk.Match(line);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var oldStart) && int.TryParse(match.Groups[2].Value, out var newStart))
                {
                    if (current is { Body.Count: > 0 } prev) hunks.Add(prev);
                    current = (oldStart, newStart, []);
                    continue;
                }
                if (current == null) continue;
                if (line.StartsWith('\\')) continue; // "\ No newline at end of file"
                if (line.Length == 0) current.Value.Body.Add(" ");
                else if (line[0] is ' ' or '+' or '-') current.Value.Body.Add(line);
            }
            if (current is { Body.Count: > 0 } last) hunks.Add(last);
            if (hunks.Count > 0)
            {
                for (var i = 0; i < hunks.Count; i++)
                    builder.Add(target, i == 0 ? from : null, hunks[i].OldStart, hunks[i].NewStart, hunks[i].Body);
                addedAny = true;
            }
            else if (action == "add")
            {
                builder.Add(target, from, 0, 1, rawLines.Select(l => "+" + l));
                addedAny = true;
            }
            else if (action == "delete")
            {
                builder.Add(target, from, 1, 0, rawLines.Select(l => "-" + l));
                addedAny = true;
            }
            else if (from != null)
            {
                builder.Add(target, from, 0, 0, []);
                addedAny = true;
            }
        }
        return addedAny ? builder.Build() : null;
    }

    private static bool AddDiffHunks(AppliedPatchBuilder builder, string path, string[] oldLines, string[] newLines)
    {
        var first = 0;
        while (first < oldLines.Length && first < newLines.Length && oldLines[first] == newLines[first]) first++;
        if (first == oldLines.Length && first == newLines.Length) return false;
        var oldEnd = oldLines.Length;
        var newEnd = newLines.Length;
        while (oldEnd > first && newEnd > first && oldLines[oldEnd - 1] == newLines[newEnd - 1]) { oldEnd--; newEnd--; }

        var ops = MyersDiff(oldLines.AsSpan(first, oldEnd - first), newLines.AsSpan(first, newEnd - first));
        if (ops == null)
        {
            var lead = Math.Max(0, first - ContextLines);
            var tail = Math.Min(oldLines.Length, oldEnd + ContextLines);
            var lines = new List<string>((first - lead) + (oldEnd - first) + (newEnd - first) + (tail - oldEnd));
            for (var i = lead; i < first; i++) lines.Add(" " + oldLines[i]);
            for (var i = first; i < oldEnd; i++) lines.Add("-" + oldLines[i]);
            for (var i = first; i < newEnd; i++) lines.Add("+" + newLines[i]);
            for (var i = oldEnd; i < tail; i++) lines.Add(" " + oldLines[i]);
            builder.Add(path, null, lead + 1, lead + 1, lines);
            return true;
        }

        // Annotate each op with its 0-based coordinates in oldLines/newLines.
        var entries = new (char Tag, string Text, int OldIdx, int NewIdx)[ops.Count];
        int oi = first, ni = first;
        for (var i = 0; i < ops.Count; i++)
        {
            var (tag, text) = ops[i];
            entries[i] = (tag, text, oi, ni);
            if (tag != '+') oi++;
            if (tag != '-') ni++;
        }

        // Partition edits into hunks separated by more than 2 * ContextLines unchanged rows.
        var editStart = -1;
        var editEnd = -1;
        var any = false;
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].Tag == ' ') continue;
            if (editStart < 0)
            {
                editStart = editEnd = i;
                continue;
            }
            if (i - editEnd - 1 <= ContextLines * 2) editEnd = i;
            else
            {
                EmitHunk(builder, path, oldLines, first, oldEnd, entries, editStart, editEnd);
                any = true;
                editStart = editEnd = i;
            }
        }
        if (editStart >= 0)
        {
            EmitHunk(builder, path, oldLines, first, oldEnd, entries, editStart, editEnd);
            any = true;
        }
        return any;
    }

    private static void EmitHunk(AppliedPatchBuilder builder, string path, string[] oldLines, int prefixLen, int oldSuffixStart,
        (char Tag, string Text, int OldIdx, int NewIdx)[] entries, int editStart, int editEnd)
    {
        var start = Math.Max(0, editStart - ContextLines);
        var end = Math.Min(entries.Length - 1, editEnd + ContextLines);
        var extraLead = Math.Max(0, ContextLines - (editStart - start));
        extraLead = start == 0 ? Math.Min(extraLead, prefixLen) : 0;
        var extraTrail = Math.Max(0, ContextLines - (end - editEnd));
        extraTrail = end == entries.Length - 1 ? Math.Min(extraTrail, oldLines.Length - oldSuffixStart) : 0;

        var oldStart = entries[start].OldIdx - extraLead + 1;
        var newStart = entries[start].NewIdx - extraLead + 1;
        var lines = new List<string>(extraLead + (end - start + 1) + extraTrail);
        for (var i = prefixLen - extraLead; i < prefixLen; i++) lines.Add(" " + oldLines[i]);
        for (var i = start; i <= end; i++) lines.Add(entries[i].Tag + entries[i].Text);
        for (var i = oldSuffixStart; i < oldSuffixStart + extraTrail; i++) lines.Add(" " + oldLines[i]);
        builder.Add(path, null, oldStart, newStart, lines);
    }

    private static List<(char Tag, string Text)>? MyersDiff(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        int n = a.Length, m = b.Length;
        var limit = Math.Min(MaxMyersEdits, n + m);
        var offset = limit + 1;
        var v = new int[2 * offset + 1];
        var trace = new List<int[]>();
        for (var d = 0; d <= limit; d++)
        {
            trace.Add((int[])v.Clone());
            for (var k = -d; k <= d; k += 2)
            {
                var down = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]);
                var x = down ? v[offset + k + 1] : v[offset + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                v[offset + k] = x;
                if (x < n || y < m) continue;
                var ops = new List<(char, string)>(n + m);
                int cx = n, cy = m;
                for (var step = d; step > 0; step--)
                {
                    var prev = trace[step];
                    var ck = cx - cy;
                    var prevK = ck == -step || (ck != step && prev[offset + ck - 1] < prev[offset + ck + 1]) ? ck + 1 : ck - 1;
                    var prevX = prev[offset + prevK];
                    var prevY = prevX - prevK;
                    while (cx > prevX && cy > prevY) { ops.Add((' ', a[--cx])); cy--; }
                    if (cx > prevX) ops.Add(('-', a[--cx]));
                    else ops.Add(('+', b[--cy]));
                }
                while (cx > 0 && cy > 0) { ops.Add((' ', a[--cx])); cy--; }
                ops.Reverse();
                return ops;
            }
        }
        return null;
    }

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

    private static string? PathLabel(string? path, string cwd, string[]? additionalRoots = null)
    {
        if (path is not { Length: > 0 and <= 4096 } || path.Any(char.IsControl)) return null;
        path = path.Replace('\\', '/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = cwd.Replace('\\', '/').TrimEnd('/') + "/";
        if (path.StartsWith(root, comparison))
            path = path[root.Length..];
        else if (additionalRoots != null)
        {
            foreach (var member in additionalRoots)
            {
                var memberRoot = member.Replace('\\', '/').TrimEnd('/') + "/";
                if (path.StartsWith(memberRoot, comparison))
                {
                    path = WorkspaceFileStore.Prefix(member) + "/" + path[memberRoot.Length..];
                    break;
                }
            }
        }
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
