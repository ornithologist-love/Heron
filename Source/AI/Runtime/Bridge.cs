using Heron.AI.MAF;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

// One process per turn. Each model stream and tool call has its own reply channel,
// so concurrently running Pregel children never consume one another's frames.
internal sealed class Bridge
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<int, Channel<JsonElement>> _requests = new();
    private int _next;

    internal static void Send(object message)
    {
        var line = JsonSerializer.Serialize(message, Json);
        if (Hosting.Output is { } output) output.TryWrite(line);
        else Console.WriteLine(line);
    }

    internal static async ValueTask<string?> ReadAsync()
    {
        if (Hosting.Input is not { } input) return await Console.In.ReadLineAsync();
        return await input.WaitToReadAsync() && input.TryRead(out var line) ? line : null;
    }

    internal async Task PumpAsync(CancellationTokenSource lifetime)
    {
        try
        {
            while (await ReadAsync() is { } line)
            {
                var frame = JsonSerializer.Deserialize<JsonElement>(line);
                if (_requests.TryGetValue(frame.GetProperty("id").GetInt32(), out var channel))
                    channel.Writer.TryWrite(frame);
            }
        }
        finally { lifetime.Cancel(); }
    }

    internal async IAsyncEnumerable<JsonElement> RequestAsync(string kind, object data,
        [EnumeratorCancellation] CancellationToken token)
    {
        var id = Interlocked.Increment(ref _next);
        var channel = Channel.CreateUnbounded<JsonElement>(new() { SingleReader = true, SingleWriter = true });
        _requests[id] = channel;
        try
        {
            Send(new { kind, id, data });
            await foreach (var frame in channel.Reader.ReadAllAsync(token))
            {
                if (frame.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
                yield return frame;
                if (frame.TryGetProperty("done", out _)) yield break;
            }
        }
        finally { _requests.TryRemove(id, out _); }
    }
}
