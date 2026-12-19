using System.Text.Json;
using System.Text.RegularExpressions;

// External agents own their web tools. Only project display metadata, never the
// tool payload, page body, or arbitrary links mentioned in terminal output.
internal static class ExternalWeb
{
    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var field) ? field : default;

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    private static string? Url(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
        !uri.IsLoopback && uri.UserInfo.Length == 0 && uri.Host.Length > 0 &&
        uri.GetLeftPart(UriPartial.Path) is { Length: <= 256 } url ? url : null;

    private static string Display(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.Length > 256) value = value[..(char.IsHighSurrogate(value[255]) ? 255 : 256)] + "…";
        if (Regex.IsMatch(value, @"(?:password|secret|token|api[_-]?key|authorization|cookie)\s*[:=]|\bbearer\s+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) return "";
        return Regex.Replace(value, @"[\s\p{Cc}]+", " ");
    }

    internal static (string Kind, string Title)? Acp(string kind, string? title, JsonElement tool)
    {
        // ACP's "search" includes local files. Only a web tool name or the
        // quoted display convention identifies a web search, never "query" alone.
        if (kind is not ("search" or "fetch" or "other" or "web_search" or "web_fetch")) return null;
        string? Argument(string field) => Text(Field(Field(tool, "args"), field)) ?? Text(Field(Field(tool, "rawInput"), field));
        var name = (Text(Field(tool, "name")) ?? Text(Field(tool, "toolName")) ?? title)?.ToLowerInvariant();
        const string suffix = " on Web";
        const string prefix = "Web Search:";
        var literal = title?.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) == true ? title[..^suffix.Length]
            : title?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true ? title[prefix.Length..].Trim() : "";
        if (literal is ['"', .., '"'] || kind == "web_search" ||
            name is "web_search" or "websearch" or "web search" or "search_web" or "search web")
        {
            var query = Argument("query") ?? Argument("searchTerm");
            if (literal is ['"', .., '"'] && string.IsNullOrWhiteSpace(query))
            {
                try { query = JsonSerializer.Deserialize<string>(literal); }
                catch (JsonException) { query = literal[1..^1]; }
            }
            return ("web_search", Display(query));
        }
        if (kind is "fetch" or "web_fetch" || name is "web_fetch" or "webfetch" or "web fetch" or "fetch_web")
            return ("web_fetch", Url(Argument("url")) ?? Url(title) ?? "");
        return null;
    }

    internal static string CodexTitle(JsonElement item)
    {
        var action = Field(item, "action");
        var type = Text(Field(action, "type"));
        if (type is "openPage" or "findInPage")
        {
            var url = Url(Text(Field(action, "url")));
            var label = type == "openPage" ? "Codex · web_fetch" : "Codex · web_find";
            if (url != null) label += " · " + url;
            if (type == "findInPage" && Display(Text(Field(action, "pattern"))) is { Length: > 0 } pattern)
                label += " · " + pattern;
            return label;
        }
        var queries = Field(action, "queries");
        var query = queries.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", queries.EnumerateArray().Select(Text).Where(s => !string.IsNullOrEmpty(s)).Take(5)) : "";
        if (query.Length == 0) query = Text(Field(action, "query")) ?? Text(Field(item, "query")) ?? "";
        query = Display(query);
        return query.Length == 0 ? "Codex · web_search" : "Codex · web_search · " + query;
    }

    internal static string? Sources(JsonElement tool)
    {
        const int limit = 5;
        var sources = new Dictionary<string, string>();
        void Add(string? address, string? title)
        {
            if (Url(address) is { } url) sources.TryAdd(url, Display(title));
        }

        var content = Field(tool, "content");
        if (content.ValueKind == JsonValueKind.Array)
            foreach (var entry in content.EnumerateArray())
            {
                var link = Field(entry, "content");
                if (Text(Field(link, "type")) == "resource_link")
                    Add(Text(Field(link, "uri")), Text(Field(link, "title")) ?? Text(Field(link, "name")));
                if (sources.Count > limit) break;
            }

        var output = Text(Field(tool, "type")) == "webSearch" ? tool : Field(tool, "rawOutput");
        foreach (var key in new[] { "sources", "results" })
        {
            var entries = Field(output, key);
            if (entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var source in entries.EnumerateArray())
            {
                if (sources.Count > limit) break;
                Add(Text(Field(source, "url")), Text(Field(source, "title")));
            }
        }
        if (sources.Count == 0)
        {
            // Cursor reports a count even when it omits the individual links.
            var count = Field(output, "referenceCount");
            return count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int n) && n >= 0
                ? $"参考来源：{n}" : null;
        }
        return JsonSerializer.Serialize(new
        {
            sources = sources.Take(limit).Select(pair => new { url = pair.Key, title = pair.Value }),
            truncated = sources.Count > limit || Field(output, "truncated").ValueKind == JsonValueKind.True
        });
    }
}
