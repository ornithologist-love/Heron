using System.Text.Json;
using System.Text.Json.Nodes;
using ZstdSharp;

// Treat legacy transcripts as documents. Never load a legacy tool, system message or approval.
internal sealed class HistoryImport(WebSettings settings)
{
    private readonly string state = settings.StateDir;
    private readonly Dictionary<string, string> _files = [];
    public sealed record Entry(string ID, string Title, long Updated);

    private sealed record LegacyRoot(string Path, string? Title, string[]? SessionIds);
    private sealed record Tables(Dictionary<string, LegacyRoot> Workspaces);
    private sealed record IndexState(string[] WorkspaceIds, string[]? ArchivedSessionIds, string[]? PinnedSessionIds);
    private sealed record LegacyIndex(IndexState Global, Tables Tables);
    private sealed record Metadata(string? Source, bool AdoptSessions = false);
    private sealed record Inspection(long Updated, bool Interactive);
    public sealed record Assignment(string Path, bool Archived, bool Unbound = false);
    private sealed record Projection(ProjectionRecord? Record);
    private sealed record ProjectionRecord(Identity? Identity, Rows? Rows);
    private sealed record Identity(string? Cwd);
    private sealed record Rows(CachedTitle? Title);
    private sealed record CachedTitle(string? Val);

    private static T? Optional<T>(string file) where T : class
    {
        try { return TurnStore.Read<T>(file); }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return null; }
    }

    public Dictionary<string, Assignment> Restore(Workspaces workspaces, Entry[] entries, bool dryRun = false)
    {
        var result = new Dictionary<string, Assignment>();
        var root = Path.Combine(state, "dsh");
        var index = Optional<LegacyIndex>(Path.Combine(root, "storages", "workspace.json"));
        var metadataFile = Path.Combine(root, "heron-ai-workspaces.json");
        var metadata = Optional<Dictionary<string, Metadata>>(metadataFile);
        var metadataReadable = metadata != null || !File.Exists(metadataFile);
        var archived = new HashSet<string>(index?.Global?.ArchivedSessionIds ?? []);
        var pins = index?.Global?.PinnedSessionIds ?? [];
        var background = new HashSet<string>();
        var personal = new List<(string Path, string? Title)>();
        foreach (var id in index?.Global?.WorkspaceIds ?? [])
        {
            if (id == null || index?.Tables?.Workspaces?.TryGetValue(id, out var row) != true ||
                row == null || string.IsNullOrWhiteSpace(row.Path)) continue;
            var meta = metadata?.GetValueOrDefault(id);
            if (meta is { AdoptSessions: true } or { Source: "automation" })
            {
                background.UnionWith(row.SessionIds ?? []);
                continue;
            }
            if (metadataReadable && meta?.Source == null) personal.Add((row.Path, row.Title));
            foreach (var session in row.SessionIds ?? [])
                if (!string.IsNullOrEmpty(session)) result.TryAdd(session, new(row.Path, archived.Contains(session)));
        }
        var pinned = pins.SelectMany(id =>
            entries.Where(e => e.Title == id && result.ContainsKey(id)).Select(ChatID));
        if (metadataReadable && index?.Global?.WorkspaceIds != null && index.Tables?.Workspaces != null)
            workspaces.RestorePersonal(personal, pinned, dryRun);
        // DSH keeps global pins even after their workspace row is removed. Recover only
        // those explicit pins, never infer membership for unattended sessions by folder.
        var recovered = new List<(string Path, string? Title)>();
        var restoredPins = new List<string>();
        foreach (var id in pins)
        {
            if (string.IsNullOrEmpty(id) || result.ContainsKey(id) || background.Contains(id) || archived.Contains(id) ||
                entries.FirstOrDefault(e => e.Title == id) is not { } entry) continue;
            var path = ProjectionFor(state, id)?.Identity?.Cwd;
            if (string.IsNullOrWhiteSpace(path)) path = settings.Workspace;
            else recovered.Add((path, null));
            result.Add(id, new(path, false));
            restoredPins.Add(ChatID(entry));
        }
        if (metadataReadable && restoredPins.Count > 0)
            workspaces.RestorePersonal(recovered, restoredPins, dryRun, "dsh-global-pins-imported.json");
        if (dryRun || (settings.ShellToken != null && !settings.GatewayOnly))
            RestoreUnbound(entries, result, archived, background, dryRun);
        if (!dryRun && metadataReadable && index?.Tables?.Workspaces != null)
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

    // DSH kept temporary conversations outside workspace.json, alongside jobs and
    // child agents. A desktop user submission is positive evidence, a cwd is not.
    private void RestoreUnbound(Entry[] entries, Dictionary<string, Assignment> result,
        HashSet<string> archived, HashSet<string> background, bool dryRun)
    {
        var file = Path.Combine(settings.WebState, "dsh-unbound-index.json");
        var previous = Optional<Dictionary<string, Inspection>>(file);
        var checks = new Dictionary<string, Inspection>();
        foreach (var entry in entries)
        {
            if (result.ContainsKey(entry.Title) || background.Contains(entry.Title)) continue;
            var check = previous?.GetValueOrDefault(entry.ID);
            if (check?.Updated != entry.Updated)
            {
                try { check = new(entry.Updated, Interactive(_files[entry.ID])); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Console.Error.WriteLine($"[History] {entry.ID}: {e.GetType().Name}");
                    continue;
                }
            }
            checks[entry.ID] = check;
            if (check.Interactive)
                result.Add(entry.Title, new(settings.Workspace, archived.Contains(entry.Title), Unbound: true));
        }
        if (!dryRun && (checks.Count != (previous?.Count ?? 0) ||
            checks.Any(pair => previous?.GetValueOrDefault(pair.Key) != pair.Value)))
        {
            try { TurnStore.Write(file, checks); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine($"[History] Index: {e.GetType().Name}"); }
        }
    }

    private static bool Interactive(string path)
    {
        static bool HasText(JsonElement source, string key) =>
            source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString());

        foreach (var line in Lines(path))
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (!root.TryGetProperty("type", out var type)) continue;
            switch (type.GetString())
            {
                case "session":
                    if (root.TryGetProperty("parentSession", out var parent) && parent.ValueKind != JsonValueKind.Null ||
                        root.TryGetProperty("delegationDepth", out var depth) && depth.ValueKind == JsonValueKind.Number && depth.GetInt32() > 0 ||
                        root.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.String &&
                            origin.GetString() is "subagent" or "automation") return false;
                    break;
                case "user/message":
                    var data = root.GetProperty("data");
                    if (!data.TryGetProperty("source", out var source) || !source.TryGetProperty("kind", out var kind) ||
                        kind.GetString() != "user") continue;
                    return HasText(source, "rpcId") || HasText(source, "clientTimeZone");
            }
        }
        return false;
    }

    private static ProjectionRecord? ProjectionFor(string state, string id) =>
        Optional<Projection>(Path.Combine(state, "dsh", "storages", "session_projcache", "sessions", id + ".json"))?.Record;

    internal string PendingTitle(Entry entry) =>
        ProjectionFor(state, entry.Title)?.Rows?.Title?.Val is { Length: > 0 } title ? title : "DSH · " + entry.Title;

    // Only the original, untouched migration checkpoint is safe to correct. A
    // manual archive, rename or other edit advances Updated even within one ms.
    internal static bool IsAutomaticArchive(ChatDocument doc, Entry entry, Assignment assignment) =>
        !assignment.Unbound && !assignment.Archived && !doc.Deleted && doc.Archived &&
        doc.ID == ChatID(entry) && doc.Updated == entry.Updated && doc.Rounds.Count == 0 &&
        doc.ReadOnly && !doc.ConfirmedFullAccess && doc.Workspace == assignment.Path;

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

    // Read old checkpoints only on explicit continuation. The immutable imported
    // transcript remains authoritative if the old files were removed or edited.
    public IReadOnlyList<WebItem> ForContinuation(ChatDocument doc, CancellationToken token)
    {
        if (doc.DSHSource == null || !_files.TryGetValue(doc.DSHSource, out var path)) return doc.Seed;
        try
        {
            var surface = new CheckpointSurface();
            var rows = ReadFile(path, checkpoints: surface, token: token).Items;
            if (surface.Applied && rows.Count == doc.Seed.Count &&
                rows.Zip(doc.Seed).All(pair => pair.First.Role == pair.Second.Role && pair.First.Text == pair.Second.Text))
                return surface.Messages.Select(row => row.Item).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or FormatException or KeyNotFoundException or ZstdException) { }
        return doc.Seed;
    }

    private sealed class CheckpointSurface
    {
        public readonly List<(long Seq, WebItem Item)> Messages = [];
        public bool Applied { get; private set; }
        private sealed record Checkpoint(string ID, HashSet<long> Replaced, string Text, long Seq);
        private Checkpoint? _pending;
        private bool _landed;

        public void Observe(JsonElement root, string? type)
        {
            // DSH follows a summary with the replacement user message. Later
            // summaries refer to that message by its new (often higher) seq.
            if (_pending != null && type == "user/message" &&
                root.GetProperty("data").TryGetProperty("source", out var source) &&
                source.GetProperty("kind").GetString() == "compact-checkpoint" &&
                source.GetProperty("compactionId").GetString() == _pending.ID &&
                root.GetProperty("seq").GetInt64() == _pending.Seq)
                _landed = true;
            if (type is not ("compaction/summary" or "compaction/end")) return;
            var data = root.GetProperty("data");
            if (data.GetProperty("compactionId").GetString() is not { Length: > 0 } id) return;
            if (type == "compaction/summary")
            {
                _pending = null;
                _landed = false;
                if (!data.TryGetProperty("shadowedSeqs", out var seqs)) return;
                var text = string.Join("\n", data.GetProperty("summary").EnumerateArray()
                    .Where(p => p.GetProperty("type").GetString() == "text").Select(p => p.GetProperty("text").GetString()));
                if (!string.IsNullOrWhiteSpace(text) && !(data.TryGetProperty("committed", out var saved) &&
                    saved.ValueKind == JsonValueKind.False))
                    _pending = new(id, seqs.EnumerateArray().Select(n => n.GetInt64()).ToHashSet(),
                        text, root.GetProperty("seq").GetInt64() + 1);
                return;
            }
            var pending = _pending;
            _pending = null;
            if (!_landed || pending is not { } checkpoint || checkpoint.ID != id ||
                data.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
                data.TryGetProperty("status", out var status) && status.GetString() != "completed") return;
            // A shadowedRange is a pair of surface positions, not a numeric interval.
            var first = Messages.FindIndex(row => checkpoint.Replaced.Contains(row.Seq));
            if (first < 0) return;
            Messages.RemoveAll(row => checkpoint.Replaced.Contains(row.Seq));
            Messages.Insert(first, (checkpoint.Seq, new("compaction", checkpoint.Text)));
            Applied = true;
        }
    }

    private static IEnumerable<string> Lines(string path)
    {
        using var file = File.OpenRead(path);
        using Stream stream = path.EndsWith(".zstd", StringComparison.Ordinal) ? new DecompressionStream(file) : file;
        using var lines = new StreamReader(stream);
        while (lines.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) yield return line;
    }

    internal static Transcript ReadFile(string path, string? profile = null) => ReadFile(path, null, default, profile);

    private static Transcript ReadFile(string path, CheckpointSurface? checkpoints, CancellationToken token, string? profile = null)
    {
        string? title = null;
        var items = new List<WebItem>();
        var files = new Dictionary<string, Upload[]>();
        var missing = 0;
        foreach (var line in Lines(path))
        {
            token.ThrowIfCancellationRequested();
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var type = root.TryGetProperty("type", out var kind) ? kind.GetString() : null;
            checkpoints?.Observe(root, type);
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
            checkpoints?.Messages.Add((root.GetProperty("seq").GetInt64(), items[^1]));
        }
        if (string.IsNullOrWhiteSpace(title) && profile != null)
            title = ProjectionFor(profile, Path.GetFileName(Path.GetDirectoryName(path))!)?.Rows?.Title?.Val;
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
        var workspaces = new Workspaces(settings);
        var entries = Inventory();
        var membership = Restore(workspaces, entries, true);
        int existing = 0, wouldUnarchive = 0, missingWorkspace = 0, ready = 0, archived = 0, messages = 0, attachments = 0, missing = 0, failed = 0;
        foreach (var entry in entries)
        {
            if (!membership.TryGetValue(entry.Title, out var assignment)) continue;
            try
            {
                var existingPath = Path.Combine(settings.WebState, "chats", ChatID(entry) + ".json");
                if (TurnStore.Read<ChatDocument>(existingPath) is { } doc)
                {
                    existing++;
                    if (IsAutomaticArchive(doc, entry, assignment)) wouldUnarchive++;
                    continue;
                }
                if (workspaces.ByPath(assignment.Path) == null) missingWorkspace++;
                var t = Load(entry.ID);
                ready++;
                if (assignment.Archived) archived++;
                messages += t.Items.Count;
                attachments += t.Files.Values.Sum(f => f.Length);
                missing += t.Missing;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            { Console.Error.WriteLine(e.GetType().Name); failed++; }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { dryRun = true, indexed = membership.Count, files = entries.Length,
            withoutTranscript = membership.Keys.Except(entries.Select(e => e.Title)).Count(),
            unlisted = entries.Count(e => !membership.ContainsKey(e.Title)), unbound = membership.Values.Count(a => a.Unbound),
            existing, wouldUnarchive, missingWorkspace,
            ready, archived, active = ready - archived, messages, attachments, missing, failed }));
        return failed == 0 ? 0 : 1;
    }
}
