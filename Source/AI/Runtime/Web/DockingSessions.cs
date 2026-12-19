using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

// Adapt the original workbench's thread and activity contracts to the same chat
// store as the main composer. No second agent loop is started for a tab.
internal static class DockingSessions
{
    private sealed record Scope(string? SessionId, string? ChildId, string? RootSessionId);
    private sealed record CardPreferences(Dictionary<string, JsonElement> Value);

    public static bool CanOpen(WebSettings settings) =>
        !settings.GatewayOnly && TurnStore.Read<CardPreferences>(Path.Combine(settings.WebState, "side-cards.json"))
            ?.Value?.GetValueOrDefault("agentOpenTools").ValueKind == JsonValueKind.True;

    public static void Register(WebApplication app, WebSettings settings, Func<string, WebChat> open,
        Workspaces workspaces, ConcurrentDictionary<string, WebChat> chats, Func<WebModels> models)
    {
        WebChat Local(HttpContext context, string? id)
        {
            HostFeatures.Local(settings, context.Request);
            WorkspaceFiles.Local(context);
            var chat = open(id ?? throw new ArgumentException("缺少会话。"));
            if (!workspaces.List().Any(w => w.Path == chat.Document.Workspace)) throw new UnauthorizedAccessException();
            return chat;
        }

        app.MapPost("/api/sidebar/sidechat.start", (HttpContext context, Scope request) =>
        {
            var parent = Local(context, request.SessionId);
            ChatDocument child;
            lock (parent.Sync)
            {
                var doc = parent.Document;
                if (doc.Archived || doc.Deleted || doc.ParentSessionId != null)
                    throw new InvalidOperationException("请从主会话打开临时对话。");
                if (doc.DSHSource != null)
                    throw new InvalidOperationException("请压缩旧版会话后再继续。");
                var model = models().Get(doc.Model);
                if (model.Agent != null || model.Gateway)
                    throw new InvalidOperationException("此渠道不支持派生对话。");
                // Snapshot only visible conversation text. Never inherit approval handles,
                // a running tool invocation, or the parent's full-access grant.
                var seed = doc.Seed.Concat(doc.Rounds.SelectMany(r => r.Items))
                    .Where(i => i.Role is "user" or "assistant" && i.Parent == null)
                    .Select(i => new WebItem(i.Role, i.Text)).ToList();
                var readOnly = doc.ReadOnly || parent.Permission == WebChat.FullAccess;
                var scope = settings.ChatScope(model, doc.Workspace);
                child = new(Guid.NewGuid().ToString(), doc.Model, doc.Workspace, readOnly, scope, seed, [])
                    { Title = "Side: New thread", ParentSessionId = doc.ID, Orchestrate = doc.Orchestrate };
            }
            var chat = new WebChat(child, settings);
            chat.Save();
            chats[child.ID] = chat;
            return new { childId = child.ID };
        });

        app.MapPost("/api/sidebar/sidechat.dispose", (HttpContext context, Scope request) =>
        {
            var child = Local(context, request.ChildId);
            if (child.Document.ParentSessionId == null) throw new ArgumentException("非临时对话。");
            // MAF releases the agent at the end of each turn. Retain the transcript.
            return new { accepted = true };
        });

        app.MapPost("/api/sidebar/subagents.live", (HttpContext context, Scope request) =>
        {
            var root = Local(context, request.RootSessionId);
            lock (root.Sync)
            {
                var live = new Dictionary<string, object>();
                foreach (var child in Children(root.Document))
                    live[child.ID!] = new { running = Busy(child), text = child.Detail ?? "" };
                return new { live };
            }
        });
        app.MapPost("/api/sidebar/workflows.list", (HttpContext context, Scope request) =>
        {
            var root = Local(context, request.RootSessionId);
            lock (root.Sync)
            {
                var runs = new List<object>();
                foreach (var round in root.Document.Rounds)
                {
                    foreach (var group in round.Items.Where(IsChild).GroupBy(i => i.Parent))
                    {
                        var operation = round.Items.FirstOrDefault(i => i.ID == group.Key);
                        var status = group.Any(Busy) ? "running" :
                            group.Any(i => i.Status == "failed") ? "failed" :
                            group.Any(i => i.Status == "interrupted") ? "cancelled" : "completed";
                        var members = group.Select((i, seq) => new { seq, label = i.Text, childId = i.ID,
                            outcome = i.Status switch { "running" or "waiting" => null, "interrupted" => "cancelled", _ => i.Status } }).ToArray();
                        runs.Add(new { runId = round.ID + "/" + group.Key, name = operation?.Text ?? round.Owner,
                            originSessionId = root.Document.ID, status, startedSeq = runs.Count, startedAt = round.Started,
                            phases = new[] { new { members } } });
                    }
                }
                return new { runs };
            }
        });
    }

    private static bool Busy(WebItem item) => item.Status is "running" or "waiting";
    // Nested tool activities use <child>/<call>. They are not additional agents.
    private static bool IsChild(WebItem item) => item is { Role: "tool", ID: not null, Parent: not null }
        && !item.ID.Contains('/');
    private static IEnumerable<WebItem> Children(ChatDocument document) =>
        document.Rounds.SelectMany(round => round.Items).Where(IsChild);

    public static object[] Catalog(ChatDocument document) => document.Rounds.SelectMany(round =>
        round.Items.Where(IsChild).Select(i => (object)new { id = i.ID, label = i.Text, createdAt = round.Started,
            mode = "one-shot", running = Busy(i) })).ToArray();
}
