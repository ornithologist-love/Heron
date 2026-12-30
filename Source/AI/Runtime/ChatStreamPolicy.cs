using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// OpenAI's typed finish reason rejects "" on intermediate SSE chunks.
// Normalize only the empty field, never the generated text or a terminal reason.
internal sealed class ChatStreamPolicy : PipelinePolicy
{
    internal sealed class IdleTimeoutException : TimeoutException { }
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(2);
    // The Chat Completions adapter drops extension fields. Forward only public summary
    // deltas, without adding them to assistant text or subsequent model requests.
    public static readonly AsyncLocal<Action<string>?> Summary = new();

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int index)
    {
        ProcessNext(message, pipeline, index);
        Wrap(message.Response);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int index)
    {
        await ProcessNextAsync(message, pipeline, index);
        Wrap(message.Response);
    }

    private static void Wrap(PipelineResponse? response)
    {
        if (response?.ContentStream is { } stream && response.Headers.TryGetValue("Content-Type", out var type) &&
            type?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            response.ContentStream = new ChatStream(stream, Summary.Value);
    }

    private sealed class ChatStream(Stream source, Action<string>? summary) : Stream
    {
        private readonly StreamReader _reader = new(source);
        private ReadOnlyMemory<byte> _pending;
        private TimeSpan _remaining = IdleLimit;

        private static void ReadSummary(string line, Action<string> emit)
        {
            using var json = JsonDocument.Parse(line.AsMemory(5));
            if (!json.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                !choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) return;
            if (delta.TryGetProperty("reasoning_summary", out var text) && text.ValueKind == JsonValueKind.String)
                emit(text.GetString()!);
            else if (delta.TryGetProperty("reasoning_details", out var details) && details.ValueKind == JsonValueKind.Array)
                foreach (var part in details.EnumerateArray())
                    if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String && type.GetString() == "reasoning.summary" &&
                        part.TryGetProperty("summary", out var value) && value.ValueKind == JsonValueKind.String)
                        emit(value.GetString()!);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (buffer.IsEmpty) return 0;
            if (_pending.IsEmpty)
            {
                // Count only time waiting for the provider. SSE heartbeats do not advance the turn.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(_remaining);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                string? line;
                try { line = await _reader.ReadLineAsync(idle.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
                {
                    throw new IdleTimeoutException();
                }
                if (line == null) return 0;
                if (line.StartsWith("data:", StringComparison.Ordinal) && !line.AsSpan(5).Trim().IsEmpty)
                    _remaining = IdleLimit;
                else if ((_remaining -= System.Diagnostics.Stopwatch.GetElapsedTime(started)) <= TimeSpan.Zero)
                    throw new IdleTimeoutException();
                if (summary != null && line.StartsWith("data:", StringComparison.Ordinal) &&
                    (line.Contains("\"reasoning_summary\"") || line.Contains("\"reasoning_details\"")))
                    ReadSummary(line, summary);
                if (line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("\"finish_reason\"", StringComparison.Ordinal))
                    line = Regex.Replace(line, @"""finish_reason""\s*:\s*""\s*""", "\"finish_reason\":null");
                _pending = Encoding.UTF8.GetBytes(line + "\n");
            }
            var count = Math.Min(buffer.Length, _pending.Length);
            _pending[..count].CopyTo(buffer);
            _pending = _pending[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _reader.Dispose();
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
