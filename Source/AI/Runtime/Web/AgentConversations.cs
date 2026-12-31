using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

internal sealed record HistoryThread(string ID, string Title, string Workspace, long Updated, string? Model);

internal static class AgentConversations
{
    internal sealed record Selection(string ID, string Path);
    internal sealed record HistorySource(string Id, string Name);
    private static readonly HistorySource[] Supported =
        [new("codex", "Codex"), new("cursor", "Cursor"), new("agy", "Antigravity")];

    internal static string? Source(ExternalAgent? agent) => agent switch
    {
        { Protocol: "codex" } => "codex",
        { Protocol: "acp" } when (agent.ProviderGroup ?? agent.ID) is "cursor" or "agy" => agent.ProviderGroup ?? agent.ID,
        _ => null
    };

    internal static HistorySource[] Sources(string[] installed, ChannelModel[] options) =>
        Supported.Where(s => installed.Contains(s.Id) || options.Any(m => Source(m.Agent) == s.Id)).ToArray();

    internal static void Register(WebApplication app, RouteGroupBuilder routes, WebSettings settings, Func<WebModels> models,
        Workspaces workspaces, ConcurrentDictionary<string, WebChat> chats)
    {
        async Task<ChannelModel[]> RoutesAsync(string source, HttpContext context, CancellationToken token)
        {
            var access = settings.Access(context);
            if (!access.Local || access.WorkspaceRelay || access.ModelGrant) throw new UnauthorizedAccessException();
            var catalog = models();
            if (!catalog.Options.Any(m => Source(m.Agent) == source))
            {
                catalog.Discover();
                await catalog.WaitForDiscoveryAsync(token);
            }
            var options = catalog.Options.Where(m => Source(m.Agent) == source).OrderByDescending(m => m.Agent!.Installed).ToArray();
            if (options.Length == 0) throw new InvalidOperationException(Tr("web.historySourceMissing"));
            return options.Where(m => m.Executor == options[0].Executor).ToArray();
        }

        Task<T> WithHistoryAsync<T>(ExternalAgent agent, CancellationToken token,
            Func<Dictionary<string, HistoryThread>, Func<string, Task<List<WebItem>>>, Task<T>> visit)
        {
            var start = agent.StartInfo(settings.Workspace, "read-only");
            return agent.Protocol == "codex" ? CodexAgent.WithHistoryAsync(start, token, visit)
                : ACPHistory.WithHistoryAsync(start, token, visit);
        }

        routes.MapGet("/api/history/{source}/threads", async (string source, HttpContext context, CancellationToken token) =>
        {
            var agent = (await RoutesAsync(source, context, token))[0].Agent!;
            var start = agent.StartInfo(settings.Workspace, "read-only");
            var threads = agent.Protocol == "codex" ? await CodexAgent.HistoryAsync(start, token)
                : await ACPHistory.HistoryAsync(start, token);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return threads.GroupBy(t => t.Workspace, comparer).Select(group => new
            {
                path = group.Key, name = workspaces.ByPath(group.Key)?.Name,
                threads = group.Select(t => new { id = t.ID, t.Title, t.Updated })
            });
        });

        string? Save(string source, HistoryThread thread, List<WebItem> messages, ChannelModel[] options, bool register)
        {
            var model = options.FirstOrDefault(m => m.Agent!.Model == thread.Model) ??
                options.FirstOrDefault(m => m.Agent!.Model == null) ?? options[0];
            lock (workspaces.Sync)
            {
                var workspace = workspaces.ByPath(thread.Workspace);
                if (workspace == null && register)
                {
                    workspaces.Select(thread.Workspace);
                    workspace = workspaces.ByPath(thread.Workspace);
                }
                if (workspace == null) return null;
                foreach (var chat in chats.Values)
                {
                    if (chat.Document.ExternalSession != thread.ID) continue;
                    lock (chat.Sync)
                    {
                        var doc = chat.Document;
                        if (doc.Deleted || doc.Archived || doc.ExternalSession != thread.ID || doc.Workspace != workspace.Path ||
                            doc.ImportedSource != null && doc.ImportedSource != source || !options.Any(m => m.ID == doc.Model)) continue;
                        chat.PersistHistoryImport(source);
                        return doc.ID;
                    }
                }
                var key = Guid.NewGuid().ToString();
                var document = new ChatDocument(key, model.ID, workspace.Path, true, settings.ChatScope(model, workspace.Path), messages, [])
                {
                    ExternalSession = thread.ID, Title = thread.Title, Updated = thread.Updated, Orchestrate = false
                };
                var imported = new WebChat(document, settings);
                imported.PersistHistoryImport(source);
                chats[key] = imported;
                return key;
            }
        }

        routes.MapPost("/api/history/{source}/threads/{id}/open", async (string source, string id, HttpContext context, CancellationToken token) =>
        {
            var options = await RoutesAsync(source, context, token);
            return await WithHistoryAsync<IResult>(options[0].Agent!, token,
                async (threads, read) =>
                {
                    if (!threads.TryGetValue(id, out var thread)) throw new InvalidOperationException(Tr("web.historyThreadMissing"));
                    var messages = await read(id);
                    token.ThrowIfCancellationRequested();
                    return Save(source, threads[id], messages, options, false) is { } key
                        ? Results.Ok(new { id = key }) : Results.Ok(new { rows = messages, path = thread.Workspace });
                });
        });

        async Task<Dictionary<string, string>> ImportAsync(string source, Selection[] selected, HttpContext context, CancellationToken token, bool register)
        {
            var options = await RoutesAsync(source, context, token);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return await WithHistoryAsync(options[0].Agent!, token,
                async (threads, read) =>
                {
                    var saved = new Dictionary<string, string>();
                    foreach (var item in selected.DistinctBy(i => i.ID))
                    {
                        if (!threads.TryGetValue(item.ID, out var thread) || !thread.Workspace.Equals(item.Path, comparison) ||
                            !register && workspaces.ByPath(thread.Workspace) == null) continue;
                        try
                        {
                            var messages = await read(item.ID);
                            token.ThrowIfCancellationRequested();
                            if (Save(source, threads[item.ID], messages, options, register) is { } key) saved[item.ID] = key;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalAgentException)
                        { /* Failed rows remain selectable for retry. Never substitute the default workspace. */ }
                    }
                    return saved;
                });
        }

        // Only the native picker may register a root. Recheck both the ID and the displayed directory before saving.
        routes.MapPost("/api/history/{source}/threads/import", (string source, Selection[] selected, HttpContext context, CancellationToken token) =>
            ImportAsync(source, selected, context, token, false));
        if (settings.HasDesktop)
            app.MapPost("/heron-ai-host/workspaces/history/{source}", (string source, Selection[] selected, HttpContext context, CancellationToken token) =>
                ImportAsync(source, selected, context, token, true));
    }
}
