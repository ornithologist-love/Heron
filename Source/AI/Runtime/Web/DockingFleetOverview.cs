using System.Collections.Concurrent;
using Node = DockingOrchestration.Node;

// Only retain the short labels and keys needed by the desktop. A detail request
// still resolves the original row in the owning chat, even for a message to another Fleet.
internal static class DockingFleetOverview
{
    internal sealed record Lane(string ID, string Name, string? Color, string? Icon, Session[] Sessions);
    internal sealed record Session(string ID, string Title, bool Leader, string? Status, Node[] Tasks);
    internal sealed record Snapshot(string? Status, Node[] Tasks);
    private const int RecentLimit = 6;

    internal static Snapshot Recent(List<WebRound> rounds, int inherited, bool active)
    {
        if (rounds.Count <= inherited) return new(null, []);
        var status = rounds[^1].Status;
        if (!active && status == "running") status = "interrupted";
        // A follow-up without delegation must not replace the last batch of work.
        var rows = DockingOrchestration.Project("", [], rounds, active, firstRound: inherited);
        var tasks = rows.Where(row => row.Summary.Kind is "agent" or "fleet")
            .Select(row => row.Summary.Kind == "agent"
                ? row.Summary with { Summary = DockingOrchestration.SummaryText(row.Assignment, 96) }
                : row.Summary);
        return new(status, Compact(tasks));
    }

    // Keep pending receipts even after a later, unrelated turn. Bound completed
    // history and show the latest exchange with each peer in each direction.
    private static Node[] Compact(IEnumerable<Node> tasks) => tasks
        .OrderByDescending(n => DockingOrchestration.IsBusy(n.Status))
        .DistinctBy(n => n.Kind == "agent" || DockingOrchestration.IsBusy(n.Status)
            ? n.ID : n.Operation + "/" + n.SessionID)
        .TakeWhile((n, index) => index < RecentLimit || DockingOrchestration.IsBusy(n.Status))
        .ToArray();

    internal static Lane[] Read(Workspaces workspaces, ConcurrentDictionary<string, WebChat> chats)
    {
        var groups = workspaces.Fleets?.List() ?? [];
        if (groups.Length == 0) return [];
        var visible = workspaces.List().Select(w => w.Path).ToHashSet(StringComparer.Ordinal);
        var lanes = new List<Lane>();
        foreach (var group in groups)
        {
            var sessions = new List<Session>();
            foreach (var id in group.Members.Prepend(group.Leader))
            {
                if (!chats.TryGetValue(id, out var chat)) continue;
                lock (chat.Sync)
                {
                    var doc = chat.Document;
                    if (doc.Deleted || doc.Archived || doc.ParentSessionId != null || doc.DSHSource != null ||
                        !visible.Contains(doc.Workspace)) continue;
                    var recent = doc.Transcript.Overview(chat.Active, doc.ForkRounds ?? 0);
                    var status = chat.PendingQuestion != null ? "waiting" :
                        chat.Running is { } run ? run.Pending == null ? "running" : "waiting" :
                        doc.Queue.Length > 0 ? "queued" : recent.Status;
                    var tasks = recent.Tasks;
                    if (doc.Queue.Length > 0)
                    {
                        var queued = DockingOrchestration.Project("", doc.Queue, [], false, target =>
                            chats.TryGetValue(target, out var peer) && !peer.Deleted && visible.Contains(peer.Document.Workspace)
                                ? peer.Document.Title : null);
                        tasks = Compact(queued.Select(r => r.Summary).Where(n => n.Kind == "fleet").Concat(tasks));
                    }
                    sessions.Add(new(id, doc.Title, id == group.Leader, status, tasks));
                }
            }
            if (sessions.Count > 0) lanes.Add(new(group.ID, group.Name, group.Color, group.Icon, [.. sessions]));
        }
        return [.. lanes];
    }
}
