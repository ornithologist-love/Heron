using System.Text.Json;
using System.Text.Json.Serialization;

// ChatDocument owns the metadata and remains the same object across view changes.
// Its copies (rename, permission changes) share the transcript until a deletion.
internal sealed class ChatTranscript(string id, List<WebItem> seed, List<WebRound> rounds)
{
    private sealed record Body(string ID, List<WebItem> Seed, List<WebRound> Rounds);
    private sealed record Index(bool HasSeed, int RoundCount, bool Running, bool Completed, bool HasOutstandingMessages, long Tokens,
        object[] Children, DockingFleetOverview.Snapshot Overview);
    private volatile Body? _body = new(id, seed, rounds);
    private Index? _index;
    private string? _file;
    private int _readers;
    private int _inherited;

    internal bool Loaded => _body != null;
    internal bool HasSeed => _body is { } body ? body.Seed.Count != 0 : _index!.HasSeed;
    internal int RoundCount => _body?.Rounds.Count ?? _index!.RoundCount;
    internal bool Running => _body is { } body ? body.Rounds.LastOrDefault()?.Status == "running" : _index!.Running;
    internal bool Completed => _body?.Rounds.Any(r => r.Status == "completed") ?? _index!.Completed;
    internal bool HasOutstandingMessages => _body?.Rounds.Any(r => r.Deliveries?.Any(d => d.Awaiting) == true)
        ?? _index!.HasOutstandingMessages;
    internal long Tokens(int? inherited) => _body?.Rounds.Skip(inherited ?? 0).Sum(r => r.Tokens) ?? _index!.Tokens;
    internal object[] Children => _body is { } body ? DockingSessions.Catalog(body.Rounds) : _index!.Children;
    internal DockingFleetOverview.Snapshot Overview(bool active, int inherited) => _body is { } body
        ? DockingFleetOverview.Recent(body.Rounds, inherited, active) : _index!.Overview;

    // A one-off read (e.g. feedback lookup) does not add anything to the catalog.
    internal List<WebItem> Seed => Read().Seed;
    internal List<WebRound> Rounds => Read().Rounds;

    private Body Read()
    {
        if (_body is { } current) return current;
        lock (this)
        {
            if (_body is { } opened) return opened;
            using var stream = File.OpenRead(_file!);
            var body = JsonSerializer.Deserialize<Body>(stream, Bridge.Json);
            return body?.ID == id && body.Seed != null && body.Rounds != null
                ? body : throw new InvalidDataException("Invalid chat transcript.");
        }
    }

    internal IDisposable Open()
    {
        lock (this)
        {
            _body ??= Read();
            _readers++;
            return new Reader(this);
        }
    }

    private sealed class Reader(ChatTranscript owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner)
            {
                if (--owner._readers == 0) owner.Unload();
            }
        }
    }

    private void Unload()
    {
        if (_file == null || _body == null) return; // Unsaved previews have no other copy.
        _index = new(HasSeed, RoundCount, Running, Completed, HasOutstandingMessages, Tokens(_inherited), Children,
            Overview(false, _inherited));
        _body = null;
    }

    internal void Save(string path, ChatDocument document)
    {
        using var reader = Open();
        // Never replace an unsaved turn with an older disk snapshot after a failed write.
        _file = null;
        TurnStore.Write(path, document);
        _inherited = document.ForkRounds ?? 0;
        _file = path;
    }

    // Existing files interleave the list metadata with messages. Skip their payloads
    // when reading the catalog, without rewriting files or maintaining a second store.
    private static readonly JsonSerializerOptions CatalogJson = new(Bridge.Json)
    {
        Converters = { new ItemReader() }
    };

    internal static ChatDocument ReadSummary(string path)
    {
        using var stream = File.OpenRead(path);
        var doc = JsonSerializer.Deserialize<ChatDocument>(stream, CatalogJson)
            ?? throw new InvalidDataException("Invalid chat document.");
        doc.Transcript._file = path;
        doc.Transcript._inherited = doc.ForkRounds ?? 0;
        doc.Transcript.Unload();
        return doc;
    }

    private sealed class ItemReader : JsonConverter<WebItem>
    {
        private sealed record Header(string Role, string? ID, string? Parent, string? Status, long? Started, WebAgent? Agent);
        private sealed record Label(string Text);
        private static readonly WebItem Omitted = new("", "");

        public override WebItem Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            // Seed items never participate in the subagent catalog.
            if (reader.CurrentDepth == 2)
            {
                if (!reader.TrySkip()) throw new JsonException();
                return Omitted;
            }
            var start = reader;
            var row = JsonSerializer.Deserialize<Header>(ref reader, Bridge.Json)!;
            if (row.ID == null) return Omitted;
            var item = new WebItem(row.Role, "", row.ID, row.Parent, row.Status, Started: row.Started) { Agent = row.Agent };
            // A child needs its label. Its parent contributes only the operation status.
            return DockingSessions.IsChild(item)
                ? item with { Text = JsonSerializer.Deserialize<Label>(ref start, Bridge.Json)!.Text } : item;
        }

        public override void Write(Utf8JsonWriter writer, WebItem value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
