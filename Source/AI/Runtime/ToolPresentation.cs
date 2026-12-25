using System.Text.Json;
using System.Text.RegularExpressions;

// Adapt only known tool results, before the generic preview truncates JSON.
internal static class ToolPresentation
{
    public static object? Create(string name, string? path, object? result)
    {
        if (result == null) return null;
        if (name is "read" or "read_lines" or "file_access_read" or "file_access_read_lines" && path != null)
        {
            var text = result switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null };
            if (text == null) return null;
            var numbered = name.EndsWith("read_lines", StringComparison.Ordinal);
            var lines = new List<object>();
            var last = 0;
            using var reader = new StringReader(text);
            while (lines.Count < 120 && reader.ReadLine() is { } line)
            {
                var number = last + 1;
                if (numbered)
                {
                    var tab = line.IndexOf('\t');
                    if (tab < 1 || !int.TryParse(line.AsSpan(0, tab), out number) || number <= last) return null;
                    line = line[(tab + 1)..];
                }
                lines.Add(new { number, text = ToolActivity.RedactPreview(line, 256) });
                last = number;
            }
            return new { path, offset = 1, lines, totalLines = last, truncated = reader.Peek() >= 0, heronRead = true };
        }
        if (name is not ("ls" or "file_access_ls" or "grep" or "file_access_grep" or "web_fetch")) return null;
        try
        {
            var value = result is JsonElement json ? json : JsonSerializer.SerializeToElement(result, Bridge.Json);
            if (name == "web_fetch")
                return Text(value, "url") is { } url && value.TryGetProperty("statusCode", out var status) && status.TryGetInt32(out var code)
                    ? new { url = ToolActivity.RedactPreview(url, 2048), statusCode = code, truncated = value.TryGetProperty("truncated", out var cut) && cut.ValueKind == JsonValueKind.True }
                    : null;
            if (value.ValueKind != JsonValueKind.Array) return null;
            var total = value.GetArrayLength();
            if (name is "ls" or "file_access_ls")
            {
                var paths = value.EnumerateArray().Take(100).Select(item =>
                {
                    var entry = Text(item, "name");
                    return entry == null ? null : ToolActivity.RedactPreview((string.IsNullOrEmpty(path) ? "" : path.TrimEnd('/', '\\') + "/") + entry, 512) +
                        (Text(item, "type") == "directory" ? "/" : "");
                }).ToArray();
                return paths.Any(entry => entry == null) ? null : new { shape = "paths", paths, total, truncated = total > paths.Length };
            }
            // The SDK supplies matching line numbers but no text per line. Never assign its snippet to every match.
            var files = value.EnumerateArray().Take(60).Select(item => new
            {
                path = Text(item, "fileName") is { } file ? ToolActivity.RedactPreview(file, 512) : null,
                matches = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("matchingLines", out var matches) && matches.ValueKind == JsonValueKind.Array
                    ? matches.EnumerateArray().Take(60).Where(line => line.ValueKind == JsonValueKind.Number && line.TryGetInt32(out var number) && number > 0)
                        .Select(line => new { lineNumber = line.GetInt32(), line = "" }).ToArray() : []
            }).ToArray();
            return files.Any(file => file.path == null) ? null : new { shape = "matches", files, total, truncated = total > files.Length || files.Any(file => file.matches.Length == 60) };
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException) { return null; }
    }

    private static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
