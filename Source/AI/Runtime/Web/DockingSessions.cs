using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

// Adapt the original workbench's thread and activity contracts to the same chat
// store as the main composer. No second agent loop is started for a tab.
internal static class DockingSessions
{
    private sealed record Scope(string? SessionId, string? ChildId, string? RootSessionId);
    private sealed record CardPreferences(Dictionary<string, JsonElement> Value);

    public static bool CanOpen(WebSettings settings) =>
        !settings.GatewayOnly && TurnStore.Read<CardPreferences>(Path.Combine(settings.WebState, "side-cards.json"))
            ?.Value?.GetValueOrDefault("agentOpenTools").ValueKind == JsonValueKind.True;

    public static void Register(RouteGroupBuilder app, WebSettings settings, Func<string, WebChat> open,
        Workspaces workspaces, ConcurrentDictionary<string, WebChat> chats, Func<WebModels> models)
    {
        WebChat Session(string? id)
        {
            var chat = open(id ?? throw new ArgumentException("缺少会话。"));
            if (!workspaces.List().Any(w => w.Path == chat.Document.Workspace)) throw new UnauthorizedAccessException();
            return chat;
        }

        app.MapGet("/api/sidebar/file-activity/{sessionID}", (string sessionID, string? operation) =>
        {
            var chat = Session(sessionID);
            lock (chat.Sync)
            {
                var doc = chat.Document;
                if (doc.Deleted) throw new KeyNotFoundException();
                using var transcript = doc.Transcript.Open();
                var rows = DockingFileActivity.Project(doc, chat.Active);
                if (operation == null)
                    return Results.Ok(new { entries = rows.Select(row => new { id = row.ID, row.Kind, row.Path, row.Time, row.Status }) });
                var match = rows.FirstOrDefault(row => row.ID == operation);
                if (match == null) return Results.NotFound();
                return Results.Ok(new { before = PreviewText(match.Before), after = PreviewText(match.Preview), error = PreviewText(match.Error),
                    isPatch = match.Hunks != null });
            }
        });

        static string? PreviewText(string? value) => value is { Length: > 262144 }
            ? value[..(char.IsHighSurrogate(value[262143]) ? 262143 : 262144)] + "\n…（预览已截断）" : value;

        app.MapPost("/api/sidebar/sidechat.start", (Scope request) =>
        {
            var parent = Session(request.SessionId);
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
                using var transcript = doc.Transcript.Open();
                var seed = doc.Seed.Concat(doc.Rounds.SelectMany(r => r.Items))
                    .Where(i => i.Role is "user" or "assistant" && i.Parent == null)
                    .Select(i => new WebItem(i.Role, i.Text)).ToList();
                var readOnly = doc.ReadOnly || parent.Permissions.Confirmed;
                var scope = settings.ChatScope(model, doc.Workspace);
                child = new(Guid.NewGuid().ToString(), doc.Model, doc.Workspace, readOnly, scope, seed, [])
                    { Title = "Side: New thread", ParentSessionId = doc.ID, Orchestrate = doc.Orchestrate };
            }
            var chat = new WebChat(child, settings);
            chat.Save();
            chats[child.ID] = chat;
            return new { childId = child.ID };
        });

        app.MapPost("/api/sidebar/sidechat.dispose", (Scope request) =>
        {
            var child = Session(request.ChildId);
            if (child.Document.ParentSessionId == null) throw new ArgumentException("非临时对话。");
            // MAF releases the agent at the end of each turn. Retain the transcript.
            return new { accepted = true };
        });

        app.MapPost("/api/sidebar/subagents.live", (Scope request) =>
        {
            var root = Session(request.RootSessionId);
            lock (root.Sync)
            {
                var live = new Dictionary<string, object>();
                foreach (var child in Threads(root.Document.Rounds))
                    live[child.ID] = new { running = child.Running, text = child.Item.Detail ?? "" };
                return new { live };
            }
        });

        app.MapGet("/api/sidebar/fleet-overview", (HttpContext context) =>
        {
            if (!settings.Access(context).Local) throw new UnauthorizedAccessException();
            return Results.Ok(new { lanes = DockingFleetOverview.Read(workspaces, chats) });
        });

        app.MapGet("/api/sidebar/orchestration/{sessionID}", (string sessionID, string? node) =>
        {
            var chat = Session(sessionID);
            lock (chat.Sync)
            {
                if (chat.Document.Deleted) return Results.NotFound();
                using var transcript = chat.Document.Transcript.Open();
                var rows = DockingOrchestration.Project(chat.Document, chat.Active, id =>
                    chats.TryGetValue(id, out var recipient) && !recipient.Deleted ? recipient.Document.Title : null);
                if (node == null) return Results.Ok(new { nodes = rows.Select(row => row.Summary) });
                var match = rows.FirstOrDefault(row => row.Summary.ID == node);
                return match == null ? Results.NotFound() : Results.Ok(DockingOrchestration.Detail(match));
            }
        });
        app.MapPost("/api/sidebar/workflows.list", (Scope request) =>
        {
            var root = Session(request.RootSessionId);
            lock (root.Sync)
            {
                var runs = new List<object>();
                foreach (var round in root.Document.Rounds)
                {
                    foreach (var group in round.Items.Where(IsChild).GroupBy(i => i.Parent))
                    {
                        var operation = round.Items.FirstOrDefault(i => i.ID == group.Key);
                        var status = group.Any(Busy) || operation != null && Busy(operation) ? "running" :
                            group.Any(i => i.Status == "failed") ? "failed" :
                            group.Any(i => i.Status == "interrupted") ? "cancelled" : "completed";
                        var phases = group.GroupBy(i => i.Agent?.Round ?? 1).OrderBy(g => g.Key).Select(phase => new
                        {
                            members = phase.OrderBy(i => i.Agent?.Seat).Select((i, seq) => new
                            {
                                seq, label = Label(i), childId = ThreadID(i),
                                outcome = i.Status switch { "running" or "waiting" => null, "interrupted" => "cancelled", _ => i.Status }
                            }).ToArray()
                        }).ToArray();
                        runs.Add(new { runId = round.ID + "/" + group.Key, name = operation?.Text ?? round.Owner,
                            originSessionId = root.Document.ID, status, startedSeq = runs.Count, startedAt = round.Started,
                            phases });
                    }
                }
                return new { runs };
            }
        });
    }

    private static bool Busy(WebItem item) => item.Status is "running" or "waiting";
    // Legacy child IDs are 32 hexadecimal digits. Nested API and ACP calls use '/' and ':' respectively.
    internal static bool IsChild(WebItem item) => item is { Role: "tool", ID: not null, Parent: not null }
        && (item.Agent != null || item.ID.Length == 32 && item.ID.All(char.IsAsciiHexDigit));

    private static string ThreadID(WebItem item) => item.Agent?.Thread ?? item.ID!;
    internal static string Label(WebItem item) => item.Agent is { Operation: "Fanout" or "GroupChat" } agent
        ? $"{item.Text} #{agent.Seat}" : item.Text;

    private sealed record ChildThread(string ID, WebItem Item, long CreatedAt, string? Status)
    {
        public bool Running => Status is "running" or "waiting";
    }

    private static IEnumerable<ChildThread> Threads(IEnumerable<WebRound> rounds)
    {
        var threads = new Dictionary<string, ChildThread>();
        foreach (var round in rounds)
        {
            foreach (var batch in round.Items.Where(IsChild).GroupBy(i => i.Parent))
            {
                var operation = round.Items.FirstOrDefault(i => i.ID == batch.Key);
                foreach (var item in batch.OrderBy(i => i.Agent?.Seat))
                {
                    var id = ThreadID(item);
                    var status = item.Status;
                    if (item.Agent is { Operation: "GroupChat" } participant && participant.Round < participant.Rounds &&
                        status == "completed" && operation != null)
                        status = Busy(operation) ? "waiting" : operation.Status;
                    var created = threads.TryGetValue(id, out var prior) ? prior.CreatedAt : item.Started ?? round.Started;
                    threads[id] = new(id, item, created, status);
                }
            }
        }
        return threads.Values;
    }

    private static string? Preview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > 96) text = text[..(char.IsHighSurrogate(text[95]) ? 95 : 96)] + "…";
        return text.ReplaceLineEndings(" ").Trim();
    }

    public static object[] Catalog(IEnumerable<WebRound> rounds) => Threads(rounds).Select(child => (object)new
    {
        child.ID, label = Label(child.Item), child.CreatedAt, mode = "one-shot", child.Running, child.Status,
        operation = child.Item.Agent?.Operation, task = Preview(child.Item.Agent?.Assignment),
        round = child.Item.Agent?.Round, rounds = child.Item.Agent?.Rounds, execution = child.Item.Agent?.Execution
    }).ToArray();
}
