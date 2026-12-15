using System.Text.Json;
using System.Text.Json.Nodes;
using ZstdSharp;

// Treat legacy transcripts as documents. Never load a legacy tool, system message or approval.
internal sealed class HistoryImport(string state)
{
    private readonly Dictionary<string, string> _files = [];
    public sealed record Entry(string ID, string Title, long Updated);

    private sealed record LegacyRoot(string Path, string? Title, string[]? SessionIds);
    private sealed record Tables(Dictionary<string, LegacyRoot> Workspaces);
    private sealed record IndexState(string[] WorkspaceIds, string[]? ArchivedSessionIds, string[]? PinnedSessionIds);
    private sealed record LegacyIndex(IndexState Global, Tables Tables);
    private sealed record Metadata(string? Source);
    public sealed record Assignment(string Path, bool Archived, string? Title = null);
    private sealed record Projection(ProjectionRecord? Record);
    private sealed record ProjectionRecord(Identity? Identity, Rows? Rows);
    private sealed record Identity(string? Cwd);
    private sealed record Rows(CachedTitle? Title);
    private sealed record CachedTitle(string? Val);

    // The transcript directory also contains background jobs and retired sessions.
    // Only explicit workspace membership belongs in the interactive chat list.
    public Dictionary<string, Assignment> Restore(Workspaces workspaces, Entry[] entries, bool dryRun = false)
    {
        var result = new Dictionary<string, Assignment>();
        var root = Path.Combine(state, "dsh");
        LegacyIndex? index;
        Dictionary<string, Metadata>? metadata;
        try
        {
            index = TurnStore.Read<LegacyIndex>(Path.Combine(root, "storages", "workspace.json"));
            if (index?.Global?.WorkspaceIds == null || index.Tables?.Workspaces == null) return result;
            metadata = TurnStore.Read<Dictionary<string, Metadata>>(Path.Combine(root, "heron-ai-workspaces.json"));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return result;
        }
        var archived = new HashSet<string>(index.Global.ArchivedSessionIds ?? []);
        var personal = new List<(string Path, string? Title)>();
        foreach (var id in index.Global.WorkspaceIds)
        {
            if (id == null || !index.Tables.Workspaces.TryGetValue(id, out var row) ||
                row == null || string.IsNullOrWhiteSpace(row.Path)) continue;
            if (metadata?.GetValueOrDefault(id)?.Source == null) personal.Add((row.Path, row.Title));
            foreach (var session in row.SessionIds ?? [])
                if (!string.IsNullOrEmpty(session)) result.TryAdd(session, new(row.Path, archived.Contains(session)));
        }
        var pinned = (index.Global.PinnedSessionIds ?? []).SelectMany(id =>
            entries.Where(e => e.Title == id && result.ContainsKey(id)).Select(ChatID));
        workspaces.RestorePersonal(personal, pinned, dryRun);
        // DSH keeps global pins even after their workspace row is removed. Recover only
        // those explicit pins, never infer membership for unattended sessions by folder.
        var recovered = new List<(string Path, string? Title)>();
        var restoredPins = new List<string>();
        foreach (var id in index.Global.PinnedSessionIds ?? [])
        {
            if (string.IsNullOrEmpty(id) || result.ContainsKey(id) || archived.Contains(id) ||
                entries.FirstOrDefault(e => e.Title == id) is not { } entry) continue;
            try
            {
                var cache = TurnStore.Read<Projection>(Path.Combine(root, "storages", "session_projcache", "sessions", id + ".json"));
                if (cache?.Record?.Identity?.Cwd is not { Length: > 0 } path) continue;
                var title = cache.Record.Rows?.Title?.Val;
                result.Add(id, new(path, false, title));
                recovered.Add((path, null));
                restoredPins.Add(ChatID(entry));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        if (restoredPins.Count > 0)
            workspaces.RestorePersonal(recovered, restoredPins, dryRun, "dsh-global-pins-imported.json");
        if (!dryRun)
        {
            try
            {
                var legacy = TurnStore.Read<JsonObject>(Path.Combine(root, "heron-ai-workspace-decorations.json"));
                if (legacy != null)
                    workspaces.RestoreIcons(index.Tables.Workspaces
                        .Where(pair => pair.Value != null && legacy["local:" + pair.Key]?["icon"] is JsonObject)
                        .Select(pair => (pair.Value.Path, legacy["local:" + pair.Key]!["icon"]!.AsObject())));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            { /* Optional artwork must not block history recovery. */ }
        }
        return result;
    }

    public Entry[] Inventory()
    {
        var root = Path.Combine(state, "dsh", "sessions");
        if (!Directory.Exists(root)) return [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var result = new List<Entry>();
        foreach (var path in Directory.EnumerateFiles(root, "session.v?.jsonl*", options)
                     .Where(p => Path.GetFileName(p) is "session.v4.jsonl.zstd" or "session.v4.jsonl" or "session.v3.jsonl.zstd" or "session.v3.jsonl")
                     .GroupBy(Path.GetDirectoryName).Select(g => g.OrderByDescending(p => p, StringComparer.Ordinal).First()))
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
        var transcript = Load(id);
        return new { title = transcript.Title, rows = transcript.Items };
    }

    internal sealed record Transcript(string Title, List<WebItem> Items, Dictionary<string, Upload[]> Files, int Missing);

    public Transcript Load(string id) => ReadFile(_files[id], state);

    internal static Transcript ReadFile(string path, string? profile = null)
    {
        using var file = File.OpenRead(path);
        using Stream stream = path.EndsWith(".zstd", StringComparison.Ordinal) ? new DecompressionStream(file) : file;
        using var lines = new StreamReader(stream);
        string? title = null;
        var items = new List<WebItem>();
        var files = new Dictionary<string, Upload[]>();
        var missing = 0;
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
            var parts = new List<string>();
            var uploads = new List<Upload>();
            foreach (var b in data.GetProperty("content").EnumerateArray())
            {
                if (b.GetProperty("type").GetString() == "text") parts.Add(b.GetProperty("text").GetString() ?? "");
                else if (b.TryGetProperty("attachment", out var a))
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "附件" : "附件";
                    parts.Add($"[附件：{name}]");
                    if (profile == null || type != "user/message") continue;
                    if (Attachment(profile, a, name) is { } upload) uploads.Add(upload);
                    else missing++;
                }
            }
            var text = string.Join("\n", parts);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var message = uploads.Count > 0 ? TurnStore.Hash(new { path, items.Count }) : null;
            if (message != null)
            {
                try { BrowserRun.Files(uploads.ToArray()); files[message] = uploads.ToArray(); }
                catch (ArgumentException) { missing += uploads.Count; }
            }
            items.Add(new(type == "user/message" ? "user" : "assistant", text, message));
        }
        return new(string.IsNullOrWhiteSpace(title) ? "历史会话" : title, items, files, missing);
    }

    private static Upload? Attachment(string profile, JsonElement a, string name)
    {
        if (!a.TryGetProperty("attachmentId", out var id) || id.GetString() is not { Length: 71 } digest ||
            !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit)) return null;
        var hash = digest[7..].ToLowerInvariant();
        var media = a.TryGetProperty("mediaType", out var m) ? m.GetString() : null;
        var path = Path.Combine(profile, "dsh", "attachments", "v1", media == null ? "file-objects" : "objects", hash[..2], hash);
        if (!File.Exists(path) || new FileInfo(path).Length > 9 * 1024 * 1024) return null;
        var bytes = File.ReadAllBytes(path);
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase)) return null;
        return new(name, media ?? "text/plain", Convert.ToBase64String(bytes));
    }

    internal static string ChatID(Entry entry) => Guid.ParseExact(entry.ID, "N").ToString();

    internal static void Persist(WebSettings settings, ChatDocument doc, Transcript transcript)
    {
        var target = Path.Combine(settings.WebState, "chats", doc.ID + ".json");
        if (File.Exists(target)) throw new IOException("Conversation already exists.");
        foreach (var (message, uploads) in transcript.Files)
        {
            Directory.CreateDirectory(Path.Combine(settings.State, "attachments"));
            var key = TurnStore.Hash(uploads);
            var path = Path.Combine(settings.State, "attachments", key);
            if (!File.Exists(path)) TurnStore.Write(path, uploads);
            doc.Attachments[message] = key;
        }
        // Preserve the DSH timestamp. This atomic file is also the migration checkpoint.
        TurnStore.Write(target, doc);
    }

    internal int DryRun()
    {
        var settings = new WebSettings { StateDir = state, Workspace = Path.Combine(state, "workspace") };
        var workspaces = new Workspaces(settings);
        var entries = Inventory();
        var membership = Restore(workspaces, entries, true);
        int existing = 0, missingWorkspace = 0, ready = 0, archived = 0, messages = 0, attachments = 0, missing = 0, failed = 0;
        foreach (var entry in entries)
        {
            if (!membership.TryGetValue(entry.Title, out var assignment)) continue;
            if (File.Exists(Path.Combine(settings.WebState, "chats", ChatID(entry) + ".json"))) { existing++; continue; }
            var offline = workspaces.ByPath(assignment.Path) == null;
            if (offline) missingWorkspace++;
            try
            {
                var t = Load(entry.ID);
                ready++;
                if (offline || assignment.Archived) archived++;
                messages += t.Items.Count;
                attachments += t.Files.Values.Sum(f => f.Length);
                missing += t.Missing;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            { Console.Error.WriteLine(e.GetType().Name); failed++; }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { dryRun = true, indexed = membership.Count, files = entries.Length,
            withoutTranscript = membership.Keys.Except(entries.Select(e => e.Title)).Count(),
            unlisted = entries.Count(e => !membership.ContainsKey(e.Title)), existing, missingWorkspace,
            ready, archived, active = ready - archived, messages, attachments, missing, failed }));
        return failed == 0 ? 0 : 1;
    }
}
