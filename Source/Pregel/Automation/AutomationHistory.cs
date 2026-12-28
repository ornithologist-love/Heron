using System.Text.Json;

namespace Heron.Pregel.Automation;

public sealed partial class AutomationStore
{
    // Only summaries and byte offsets survive a read. Keep the large steps/artifacts
    // in the original JSONL until a caller explicitly requests that run.
    private sealed record HistoryLine(long Offset, AutomationRunRecord Record)
    {
        public (DateTime Written, long Length)? ProgressStamp;
        public AutomationRunRecord? Progress;
    }

    private sealed class HistoryIndex((DateTime Written, long Length) stamp, HistoryLine[] lines)
    {
        public readonly (DateTime Written, long Length) Stamp = stamp;
        public readonly HistoryLine[] Lines = lines;
        public IReadOnlyList<AutomationRunRecord>? Summaries;
    }

    private readonly Dictionary<string, HistoryIndex> _historyCache = new(StringComparer.Ordinal);

    private static FileStream OpenHistory(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static (DateTime Written, long Length) Stamp(FileStream file) =>
        (File.GetLastWriteTimeUtc(file.SafeFileHandle), file.Length);

    // An open handle pins one generation even if another process replaces the file.
    private HistoryIndex Index(string taskId, FileStream file)
    {
        var stamp = Stamp(file);
        if (_historyCache.TryGetValue(taskId, out var index) && index.Stamp == stamp) return index;
        return _historyCache[taskId] = new(stamp, ReadLines(file).ToArray());
    }

    private static IEnumerable<HistoryLine> ReadLines(FileStream file)
    {
        var length = file.Length;
        while (file.Position < length)
        {
            var offset = file.Position;
            using var line = new JsonLine(file);
            AutomationRunRecord? record;
            try { record = JsonSerializer.Deserialize<AutomationRunRecord>(line, AutomationJson.Summary); }
            catch (JsonException)
            {
                line.CopyTo(Stream.Null); // Skip the rest of a torn line only.
                continue;
            }
            if (record != null && !string.IsNullOrEmpty(record.RunId)) yield return new(offset, record);
        }
    }

    private HistoryIndex? CurrentIndex(string taskId)
    {
        var path = HistoryFile(taskId);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _historyCache.Remove(taskId);
            return null;
        }
        if (_historyCache.TryGetValue(taskId, out var index) && index.Stamp == (info.LastWriteTimeUtc, info.Length))
            return index;
        using var file = OpenHistory(path);
        return Index(taskId, file);
    }

    private static bool Executing(AutomationRunRecord run) =>
        run.Status is AutomationRunStatus.Queued or AutomationRunStatus.Running;

    private static bool SameOwner(AutomationRunRecord left, AutomationRunRecord right) =>
        left.OwnerProcessId == right.OwnerProcessId && left.OwnerStartedUtcTicks == right.OwnerStartedUtcTicks;

    private string ProgressFile(string taskId, string runId) => RunFile(taskId, runId) + ".progress";

    private AutomationRunRecord? ReadProgress(string taskId, AutomationRunRecord initial, JsonSerializerOptions options)
    {
        try
        {
            using var file = OpenHistory(ProgressFile(taskId, initial.RunId));
            var run = JsonSerializer.Deserialize<AutomationRunRecord>(file, options);
            return run != null && run.TaskId == taskId && run.RunId == initial.RunId && Executing(run)
                && run.Revision > initial.Revision && SameOwner(run, initial) ? run : null;
        }
        catch (FileNotFoundException) { return null; } // The owner just committed its final record.
        catch (JsonException) { return null; }
    }

    /// <summary>Cached metadata. Each running owner replaces only its own progress file.</summary>
    public IReadOnlyList<AutomationRunRecord> HistorySummaries(string taskId)
    {
        lock (_gate)
        {
            var index = CurrentIndex(taskId);
            if (index == null) return [];
            foreach (var line in index.Lines)
            {
                if (!Executing(line.Record)) continue;
                var info = new FileInfo(ProgressFile(taskId, line.Record.RunId));
                (DateTime, long)? stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
                if (line.ProgressStamp == stamp) continue;
                line.Progress = stamp != null ? ReadProgress(taskId, line.Record, AutomationJson.Summary) : null;
                line.ProgressStamp = stamp;
                index.Summaries = null;
            }
            return index.Summaries ??= Array.AsReadOnly(index.Lines.Select(line => line.Progress ?? line.Record).ToArray());
        }
    }

    private AutomationRunRecord ReadRecord(string taskId, FileStream file, HistoryLine line)
    {
        if (Executing(line.Record) && ReadProgress(taskId, line.Record, AutomationJson.Line) is { } progress)
            return progress;
        file.Position = line.Offset;
        using var data = new JsonLine(file);
        return JsonSerializer.Deserialize<AutomationRunRecord>(data, AutomationJson.Line)!;
    }

    public IReadOnlyList<AutomationRunRecord> History(string taskId)
    {
        lock (_gate)
        {
            var path = HistoryFile(taskId);
            if (!File.Exists(path)) return [];
            using var file = OpenHistory(path);
            var records = new List<AutomationRunRecord>();
            foreach (var line in Index(taskId, file).Lines)
            {
                try { records.Add(ReadRecord(taskId, file, line)); }
                catch (JsonException) { /* A malformed body only loses this record. */ }
            }
            return records.AsReadOnly();
        }
    }

    public AutomationRunRecord? FindRun(string taskId, string runId)
    {
        lock (_gate)
        {
            var path = HistoryFile(taskId);
            if (!File.Exists(path)) return null;
            using var file = OpenHistory(path);
            var line = Index(taskId, file).Lines.FirstOrDefault(row => row.Record.RunId == runId);
            if (line == null) return null;
            try { return ReadRecord(taskId, file, line); }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>Persist initial and final records in the task journal. Never trim pending deliveries.</summary>
    public void Upsert(AutomationRunRecord record)
    {
        lock (_gate)
        {
            using var update = BeginUpdate();
            var path = HistoryFile(record.TaskId);
            using var input = File.Exists(path) ? OpenHistory(path) : null;
            var lines = input == null ? [] : Index(record.TaskId, input).Lines;
            if (Executing(record) && lines.Any(line => line.Record.RunId == record.RunId
                && Executing(line.Record) && SameOwner(record, line.Record) && record.Revision > line.Record.Revision))
            {
                WriteAtomic(ProgressFile(record.TaskId, record.RunId),
                    output => JsonSerializer.Serialize(output, record, AutomationJson.Line));
                return;
            }

            var next = new HistoryLine(-1, record);
            var entries = lines.Where(line => line.Record.RunId != record.RunId).Append(next).ToArray();
            static bool Retain(HistoryLine row) => !row.Record.IsFinished
                || row.Record.RemoteRequestId != null && !row.Record.RemoteReportComplete;
            var kept = entries.Where(Retain).Concat(entries.Where(row => !Retain(row))
                .OrderBy(row => row.Record.QueuedAt).TakeLast(HistoryLimit)).OrderBy(row => row.Record.QueuedAt);
            WriteAtomic(path, output =>
            {
                foreach (var row in kept)
                {
                    if (ReferenceEquals(row, next)) JsonSerializer.Serialize(output, record, AutomationJson.Line);
                    else
                    {
                        input!.Position = row.Offset;
                        using var line = new JsonLine(input);
                        line.CopyTo(output, 32768);
                    }
                    output.WriteByte((byte)'\n');
                }
            });
            _historyCache.Remove(record.TaskId);
            // A terminal record always wins, even after a crash between replace and deletion.
            if (lines.Any(row => row.Record.RunId == record.RunId && Executing(row.Record)))
                File.Delete(ProgressFile(record.TaskId, record.RunId));
        }
    }

    // Expose exactly one UTF-8 line without allocating a UTF-16 string for a whole run.
    private sealed class JsonLine(FileStream source) : Stream
    {
        private bool _ended;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_ended) return 0;
            var count = source.Read(buffer);
            var newline = buffer[..count].IndexOf((byte)'\n');
            if (newline < 0) return count;
            source.Position -= count - newline - 1;
            _ended = true;
            return newline;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }
}
