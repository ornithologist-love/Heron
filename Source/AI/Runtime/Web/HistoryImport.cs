using System.Text.Json;
using ZstdSharp;

// Treat legacy transcripts as documents. Never load a legacy tool, system message or approval.
internal sealed class HistoryImport(string state)
{
    private readonly Dictionary<string, string> _files = [];
    public sealed record Entry(string ID, string Title, long Updated);

    public Entry[] Inventory()
    {
        var root = Path.Combine(state, "dsh", "sessions");
        if (!Directory.Exists(root)) return [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var result = new List<Entry>();
        foreach (var path in Directory.EnumerateFiles(root, "session.v4.jsonl*", options)
                     .Where(p => Path.GetFileName(p) is "session.v4.jsonl.zstd" or "session.v4.jsonl"))
        {
            var id = TurnStore.Hash(Path.GetRelativePath(root, path));
            _files[id] = path;
            var updated = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
            result.Add(new(id, Path.GetFileName(Path.GetDirectoryName(path))!, updated));
        }
        return result.OrderByDescending(i => i.Updated).ToArray();
    }

    public object Read(string id)
    {
        var (title, rows) = Load(id);
        return new { title, rows };
    }

    public (string Title, List<WebItem> Items) Load(string id)
    {
        var path = _files[id];
        using var file = File.OpenRead(path);
        using Stream stream = path.EndsWith(".zstd", StringComparison.Ordinal) ? new DecompressionStream(file) : file;
        using var lines = new StreamReader(stream);
        string? title = null;
        var items = new List<WebItem>();
        while (lines.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var type = root.TryGetProperty("type", out var kind) ? kind.GetString() : null;
            if (type is not ("user/message" or "assistant/message" or "session/title")) continue;
            var data = root.GetProperty("data");
            if (type == "session/title") { title = data.GetProperty("title").GetString(); continue; }
            if (type == "assistant/message") data = data.GetProperty("message");
            else if (!data.TryGetProperty("source", out var source) ||
                source.GetProperty("kind").GetString() is not ("user" or "user-question-reply")) continue;
            var text = string.Join("\n", data.GetProperty("content").EnumerateArray()
                .Where(b => b.GetProperty("type").GetString() == "text").Select(b => b.GetProperty("text").GetString()));
            if (!string.IsNullOrWhiteSpace(text)) items.Add(new(type == "user/message" ? "user" : "assistant", text));
        }
        return (title ?? "历史会话", items);
    }
}
