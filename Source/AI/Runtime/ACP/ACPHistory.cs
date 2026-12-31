using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static ExternalAgent;

// Discovery and replay share a short-lived, read-only ACP connection. No prompts or MCP servers.
internal static class ACPHistory
{
    internal static Task<List<HistoryThread>> HistoryAsync(ProcessStartInfo start, CancellationToken token) =>
        WithHistoryAsync(start, token, (threads, _) => Task.FromResult(threads.Values.ToList()));

    internal static async Task<T> WithHistoryAsync<T>(ProcessStartInfo start, CancellationToken token,
        Func<Dictionary<string, HistoryThread>, Func<string, Task<List<WebItem>>>, Task<T>> visit)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var peer = Process.Start(start) ?? throw new IOException();
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(token);
            batch.CancelAfter(TimeSpan.FromMinutes(3));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);
            // Closing the process also unblocks stdio on platforms with synchronous pipes.
            using var abort = timeout.Token.Register(() =>
            {
                try { if (!peer.HasExited) peer.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                _ = peer.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                peer.StandardInput.NewLine = "\n";
                var connection = new Connection(peer.StandardOutput, peer.StandardInput, timeout.Token);
                await connection.ListAsync();
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                return await visit(connection.Threads, ReadAsync);

                async Task<List<WebItem>> ReadAsync(string id)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    try
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        return await connection.ReadAsync(id);
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException or JsonException)
                    {
                        // A broken stream cannot be reused. Fail remaining rows without losing earlier imports.
                        timeout.Cancel();
                        token.ThrowIfCancellationRequested();
                        throw new ExternalAgentException(Tr("web.historyReadFailed"));
                    }
                    finally { timeout.CancelAfter(Timeout.InfiniteTimeSpan); }
                }
            }
            finally { timeout.Cancel(); }
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is ExternalAgentException or OperationCanceledException or IOException or InvalidDataException or
                JsonException or System.ComponentModel.Win32Exception)
        { throw new InvalidOperationException(Tr("web.historyReadFailed"), e); }
    }

    internal sealed class Connection(TextReader input, TextWriter output, CancellationToken token)
    {
        private int _sequence;
        internal Dictionary<string, HistoryThread> Threads { get; } = new(StringComparer.Ordinal);

        internal async Task ListAsync()
        {
            var init = await RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { },
                clientInfo = new { name = "Heron.AI", version = "1.0" } });
            if (!init.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var v) || v != 1 ||
                !init.TryGetProperty("agentCapabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object ||
                !capabilities.TryGetProperty("loadSession", out var load) || load.ValueKind != JsonValueKind.True ||
                !capabilities.TryGetProperty("sessionCapabilities", out var sessions) || sessions.ValueKind != JsonValueKind.Object ||
                !sessions.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(Tr("web.historyUnsupported"));

            // Some agents ignore the cwd filter. Normalize the full catalog before workspace matching.
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var page = await RequestAsync("session/list", cursor == null ? new { } : new { cursor });
                if (!page.TryGetProperty("sessions", out var rows) || rows.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException();
                foreach (var row in rows.EnumerateArray())
                {
                    if (StringField(row, "sessionId") is not { Length: > 0 } id ||
                        Workspace(StringField(row, "cwd")) is not { } path) continue;
                    var title = StringField(row, "title")?.Trim();
                    if (string.IsNullOrEmpty(title)) title = id;
                    if (title.Length > 160) title = title[..(char.IsHighSurrogate(title[158]) ? 158 : 159)] + "…";
                    var updated = row.TryGetProperty("updatedAt", out var at) && at.ValueKind == JsonValueKind.String &&
                        at.TryGetDateTimeOffset(out var date) ? date.ToUnixTimeMilliseconds() : 0;
                    Threads.TryAdd(id, new(id, title, path, updated, null));
                }
                cursor = StringField(page, "nextCursor");
                if (!string.IsNullOrEmpty(cursor) && !cursors.Add(cursor)) throw new InvalidDataException();
            } while (!string.IsNullOrEmpty(cursor));
        }

        private static string? Workspace(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            // Antigravity uses /C:/... on Windows. Pass the same local path as a normal ACP resume.
            if (OperatingSystem.IsWindows() && path is ['/', _, ':', '/', ..] && char.IsAsciiLetter(path[1]))
                path = path[1..];
            if (!Path.IsPathFullyQualified(path)) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }

        internal async Task<List<WebItem>> ReadAsync(string id)
        {
            if (!Threads.TryGetValue(id, out var thread)) throw new InvalidDataException();
            var messages = new List<WebItem>();
            var text = new StringBuilder();
            string? role = null, messageID = null;
            void Flush()
            {
                var value = text.ToString();
                if (role != null && !string.IsNullOrWhiteSpace(value)) messages.Add(new(role, value, messageID));
                text.Clear();
            }
            void Replay(JsonElement data)
            {
                if (StringField(data, "sessionId") != id || !data.TryGetProperty("update", out var update)) return;
                var nextRole = StringField(update, "sessionUpdate") switch
                {
                    "user_message_chunk" => "user",
                    "agent_message_chunk" => "assistant",
                    _ => null
                };
                if (nextRole == null || !update.TryGetProperty("content", out var content) ||
                    StringField(content, "type") != "text" || StringField(content, "text") is not { } chunk) return;
                var nextID = StringField(update, "messageId");
                if (role != nextRole || messageID != nextID) Flush();
                role = nextRole;
                messageID = nextID;
                text.Append(chunk);
            }

            var result = await RequestAsync("session/load",
                new { sessionId = id, cwd = thread.Workspace, mcpServers = Array.Empty<object>() }, Replay);
            Flush();
            if (messages.Count == 0 || StringField(result, "sessionId") is { } loaded && loaded != id)
                throw new ExternalAgentException(Tr("web.historyReadFailed"));
            var model = StringField(ModelOption(result), "currentValue") ??
                (result.TryGetProperty("models", out var models) ? StringField(models, "currentModelId") : null);
            if (!string.IsNullOrWhiteSpace(model)) Threads[id] = thread with { Model = model };
            return messages;
        }

        private Task SendAsync(object frame) =>
            output.WriteLineAsync(JsonSerializer.Serialize(frame, Bridge.Json).AsMemory(), token);

        private async Task<JsonElement> RequestAsync(string method, object args, Action<JsonElement>? replay = null)
        {
            var id = ++_sequence;
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = args });
            while (await input.ReadLineAsync(token) is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var frame = doc.RootElement;
                if (frame.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                var hasID = frame.TryGetProperty("id", out var reply);
                if (StringField(frame, "method") is { } incoming)
                {
                    if (hasID)
                        await SendAsync(new { jsonrpc = "2.0", id = reply, error = new { code = -32601, message = "Method not supported" } });
                    else if (incoming == "session/update" && frame.TryGetProperty("params", out var data)) replay?.Invoke(data);
                    continue;
                }
                if (!hasID || reply.ValueKind != JsonValueKind.Number || !reply.TryGetInt32(out var number) || number != id)
                    throw new InvalidDataException();
                if (!frame.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                    throw new ExternalAgentException(Tr("web.historyReadFailed"));
                return result.Clone();
            }
            throw new EndOfStreamException();
        }
    }
}
