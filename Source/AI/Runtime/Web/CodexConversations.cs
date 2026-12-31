using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

internal static class CodexConversations
{
    internal sealed record Selection(string ID, string Path);

    internal static void Register(WebApplication app, RouteGroupBuilder routes, WebSettings settings, Func<WebModels> models,
        Workspaces workspaces, ConcurrentDictionary<string, WebChat> chats)
    {
        async Task<ChannelModel[]> RoutesAsync(HttpContext context, CancellationToken token)
        {
            var access = settings.Access(context);
            if (!access.Local || access.WorkspaceRelay || access.ModelGrant) throw new UnauthorizedAccessException();
            var catalog = models();
            if (!catalog.Options.Any(m => m.Agent?.Protocol == "codex"))
            {
                catalog.Discover();
                await catalog.WaitForDiscoveryAsync(token);
            }
            var options = catalog.Options.Where(m => m.Agent?.Protocol == "codex").OrderByDescending(m => m.Agent!.Installed).ToArray();
            if (options.Length == 0) throw new InvalidOperationException(Tr("web.codexMissing"));
            return options.Where(m => m.Executor == options[0].Executor).ToArray();
        }

        routes.MapGet("/api/codex/threads", async (HttpContext context, CancellationToken token) =>
        {
            var agent = (await RoutesAsync(context, token))[0].Agent!;
            var threads = await CodexAgent.HistoryAsync(agent.StartInfo(settings.Workspace, "read-only"), token);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return threads.GroupBy(t => t.Workspace, comparer).Select(group => new
            {
                path = group.Key, name = workspaces.ByPath(group.Key)?.Name,
                threads = group.Select(t => new { id = t.ID, t.Title, t.Updated })
            });
        });

        string? Save(CodexAgent.HistoryThread thread, List<WebItem> messages, ChannelModel[] options, bool register)
        {
            var model = options.FirstOrDefault(m => m.Agent!.Model == thread.Model) ?? options[0];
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
                            !options.Any(m => m.ID == doc.Model)) continue;
                        chat.PersistCodexImport();
                        return doc.ID;
                    }
                }
                var key = Guid.NewGuid().ToString();
                var document = new ChatDocument(key, model.ID, workspace.Path, true, settings.ChatScope(model, workspace.Path), messages, [])
                {
                    ExternalSession = thread.ID, Title = thread.Title, Updated = thread.Updated, Orchestrate = false
                };
                var imported = new WebChat(document, settings);
                imported.PersistCodexImport();
                chats[key] = imported;
                return key;
            }
        }

        routes.MapPost("/api/codex/threads/{id}/open", async (string id, HttpContext context, CancellationToken token) =>
        {
            var options = await RoutesAsync(context, token);
            return await CodexAgent.WithHistoryAsync<IResult>(options[0].Agent!.StartInfo(settings.Workspace, "read-only"), token,
                async (threads, read) =>
                {
                    if (!threads.TryGetValue(id, out var thread)) throw new InvalidOperationException(Tr("web.codexThreadMissing"));
                    var messages = await read(id);
                    token.ThrowIfCancellationRequested();
                    return Save(thread, messages, options, false) is { } key
                        ? Results.Ok(new { id = key }) : Results.Ok(new { rows = messages, path = thread.Workspace });
                });
        });

        async Task<Dictionary<string, string>> ImportAsync(Selection[] selected, HttpContext context, CancellationToken token, bool register)
        {
            var options = await RoutesAsync(context, token);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return await CodexAgent.WithHistoryAsync(options[0].Agent!.StartInfo(settings.Workspace, "read-only"), token,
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
                            if (Save(thread, messages, options, register) is { } key) saved[item.ID] = key;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalAgentException)
                        { /* Failed rows remain selectable for retry. Never substitute the default workspace. */ }
                    }
                    return saved;
                });
        }

        // Only the native picker may register a root. Recheck both the ID and the displayed directory before saving.
        routes.MapPost("/api/codex/threads/import", (Selection[] selected, HttpContext context, CancellationToken token) =>
            ImportAsync(selected, context, token, false));
        if (settings.HasDesktop)
            app.MapPost("/heron-ai-host/workspaces/codex", (Selection[] selected, HttpContext context, CancellationToken token) =>
                ImportAsync(selected, context, token, true));
    }
}
