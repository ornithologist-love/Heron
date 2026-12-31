using System.Diagnostics;
using System.Text.Json;

internal static partial class CodexAgent
{
    internal sealed record HistoryThread(string ID, string Title, string Workspace, long Updated, string? Model);

    // Ask the same launcher that will resume the conversation. Never accept a rollout path from the Web page.
    internal static Task<List<HistoryThread>> HistoryAsync(ProcessStartInfo start, CancellationToken token) =>
        HistoryQueryAsync(start, ListThreadsAsync, token);

    private static async Task<T> HistoryQueryAsync<T>(ProcessStartInfo start, Func<Connection, CancellationToken, Task<T>> query,
        CancellationToken token)
    {
        try { return await QueryAsync(start, query, token, 60); }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is ExternalAgentException or OperationCanceledException or IOException or JsonException or System.ComponentModel.Win32Exception)
        { throw new InvalidOperationException(Tr("web.codexHistoryFailed"), e); }
    }

    private static async Task<List<HistoryThread>> ListThreadsAsync(Connection rpc, CancellationToken token)
    {
        var rows = new List<HistoryThread>();
        var seen = new HashSet<string>();
        string? cursor = null;
        do
        {
            var page = await rpc.RequestAsync("thread/list", new
            {
                archived = false, modelProviders = Array.Empty<string>(), sortKey = "updated_at", limit = 100, cursor
            }, token);
            foreach (var item in page.GetProperty("data").EnumerateArray())
            {
                if (Value(item, "id") is not { Length: > 0 } id || Value(item, "cwd") is not { Length: > 0 } cwd ||
                    Value(item, "parentThreadId") != null || Value(item, "attachedToThreadId") != null ||
                    item.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _) ||
                    item.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True ||
                    item.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind == JsonValueKind.True ||
                    !seen.Add(id)) continue;
                if (OperatingSystem.IsWindows() && cwd.StartsWith(@"\\?\") && Path.IsPathFullyQualified(cwd[4..])) cwd = cwd[4..];
                if (Path.IsPathFullyQualified(cwd)) cwd = Path.GetFullPath(cwd);
                var title = Value(item, "name")?.Trim();
                if (string.IsNullOrEmpty(title)) title = Value(item, "preview")?.Trim();
                if (string.IsNullOrEmpty(title)) title = "Codex · " + id;
                if (title.Length > 160) title = title[..(char.IsHighSurrogate(title[158]) ? 158 : 159)] + "…";
                rows.Add(new(id, title, Path.TrimEndingDirectorySeparator(cwd),
                    item.GetProperty("updatedAt").GetInt64() * 1000, Value(item, "model")));
            }
            cursor = Next(page, cursor);
        } while (cursor != null);
        return rows;
    }

    private static string? Next(JsonElement page, string? previous)
    {
        if (Value(page, "nextCursor") is not { Length: > 0 } next) return null;
        return next != previous ? next : throw new InvalidDataException();
    }

    // Share one CLI and one fresh membership check across a batch. Load only the selected conversations.
    internal static Task<T> WithHistoryAsync<T>(ProcessStartInfo start, CancellationToken token,
        Func<Dictionary<string, HistoryThread>, Func<string, Task<List<WebItem>>>, Task<T>> visit) =>
        HistoryQueryAsync(start, async (rpc, ct) => await visit(
            (await ListThreadsAsync(rpc, ct)).ToDictionary(t => t.ID), id => ReadMessagesAsync(rpc, id, ct)), token);

    private static async Task<List<WebItem>> ReadMessagesAsync(Connection rpc, string id, CancellationToken ct)
    {
        List<WebItem> messages = [];
        string? cursor = null;
        do
        {
            var page = await rpc.RequestAsync("thread/turns/list", new
            {
                threadId = id, sortDirection = "asc", limit = 100, cursor
            }, ct);
            foreach (var turn in page.GetProperty("data").EnumerateArray())
            foreach (var item in turn.GetProperty("items").EnumerateArray())
            {
                var user = Value(item, "type") == "userMessage";
                var text = user ? string.Join("\n", item.GetProperty("content").EnumerateArray()
                    .Where(part => Value(part, "type") == "text").Select(part => Value(part, "text"))) :
                    Value(item, "type") == "agentMessage" && Value(item, "phase") != "commentary" ? Value(item, "text") : null;
                if (!string.IsNullOrWhiteSpace(text))
                    messages.Add(new(user ? "user" : "assistant", text, Value(item, "id"),
                        Started: item.TryGetProperty("startedAtMs", out var at) && at.ValueKind == JsonValueKind.Number ? at.GetInt64() : null));
            }
            cursor = Next(page, cursor);
        } while (cursor != null);
        return messages;
    }
}
