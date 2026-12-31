// The desktop graph is a read-only projection of recorded orchestration. It
// neither reconstructs an executor nor accepts commands from a graph node.
internal static class DockingOrchestration
{
    private const int NodeLimit = 180;
    internal sealed record Node(string ID, string? ParentID, string Kind, string Title, string? Status, string? Operation,
        string? SessionID = null, string? Summary = null, string? DeliveryID = null);
    internal sealed record Row(Node Summary, WebItem? Item = null, string? Assignment = null, string? Reply = null,
        WebRound? Incoming = null);

    public static IReadOnlyList<Row> Project(ChatDocument document, bool active, Func<string, string?>? sessionName = null)
        => Project(document.Title, document.Queue, document.Rounds, active, sessionName);

    internal static IReadOnlyList<Row> Project(string title, WebPrompt[] queue, IReadOnlyList<WebRound> rounds,
        bool active, Func<string, string?>? sessionName = null, int firstRound = 0)
    {
        var result = new List<Row> { new(new("root", null, "main", SummaryText(title, 120) ?? "主会话", active ? "running" : null, null)) };
        // A receipt can remain live after its sender has finished. Never infer it from the sender's busy flag.
        foreach (var pending in queue)
        {
            if (pending.Origin is { } from)
                Incoming(pending.ID, from, pending.Text, "queued");
            if (pending.FleetTargets is { Length: > 0 } targets)
                Outgoing(pending.ID, targets.Select(id => new FleetDelivery(id, id, sessionName?.Invoke(id) ?? id,
                    pending.Text, "queued", Manual: true)).ToArray(), false);
        }
        for (var roundIndex = rounds.Count - 1; roundIndex >= firstRound && result.Count < NodeLimit; roundIndex--)
        {
            var round = rounds[roundIndex];
            var live = active && roundIndex == rounds.Count - 1 && round.Status == "running";
            if (round.Origin is { } origin)
                Incoming(round.ID, origin, round.Items.FirstOrDefault(i => i.Role == "user")?.Text, Status(round.Status, live), round);
            if (round.Deliveries is { Count: > 0 } messages)
                Outgoing(round.ID, messages, live);
            if (!round.Items.Any(DockingSessions.IsChild)) continue;
            var batch = round.Items.Select((item, index) => (Item: item, Index: index)).Where(x => DockingSessions.IsChild(x.Item))
                .GroupBy(x => x.Item.Parent!, StringComparer.Ordinal).ToDictionary(group => group.Key, StringComparer.Ordinal);
            if (batch.Count == 0) continue;
            var agents = batch.Values.SelectMany(g => g).Select(x => x.Item.ID!).ToHashSet(StringComparer.Ordinal);
            var operations = new Dictionary<string, WebItem>(StringComparer.Ordinal);
            foreach (var item in round.Items)
                if (item is { Role: "tool", ID: { } id } && batch.ContainsKey(id)) operations.TryAdd(id, item);
            var nested = batch.Values.ToLookup(group => operations.GetValueOrDefault(group.Key)?.Parent ?? "", StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in batch.Values.Reverse())
            {
                if (operations.GetValueOrDefault(group.Key)?.Parent is { } owner && agents.Contains(owner)) continue;
                AddRun(group, "root");
            }
            // Malformed or incomplete legacy parent references must not hide the batch.
            foreach (var group in batch.Values) AddRun(group, "root");

            void AddRun(IGrouping<string, (WebItem Item, int Index)> group, string parent)
            {
                if (result.Count >= NodeLimit || !visited.Add(group.Key)) return;
                var operation = operations.GetValueOrDefault(group.Key);
                var runID = $"{round.ID}/run/{group.First().Index}";
                var op = group.First().Item.Agent?.Operation;
                var states = group.Select(x => Status(x.Item.Status, live)).Append(Status(operation?.Status, live)).ToArray();
                var state = states.Any(IsBusy) ? "running" : states.Contains("failed") ? "failed" : states.Contains("interrupted")
                    ? "interrupted" : states.Contains("completed") ? "completed" : null;
                result.Add(new(new(runID, parent, "run", SummaryText(operation?.Text ?? op, 120) ?? "编排", state, op), operation));
                var phases = group.GroupBy(x => x.Item.Agent?.Round ?? 1).OrderBy(g => g.Key).ToArray();
                foreach (var phase in phases)
                {
                    if (result.Count >= NodeLimit) break;
                    var phaseID = runID;
                    if (phases.Length > 1 || op == "GroupChat")
                    {
                        phaseID += "/phase/" + phase.Key;
                        result.Add(new(new(phaseID, runID, "phase", $"第 {phase.Key} 轮", null, op)));
                    }
                    foreach (var (item, index) in phase.OrderBy(x => x.Item.Agent?.Seat ?? 0))
                    {
                        if (result.Count >= NodeLimit) return;
                        var id = $"{round.ID}/member/{index}";
                        var status = Status(item.Status, live);
                        if (item.Agent is { Operation: "GroupChat" } agent && agent.Round < agent.Rounds && status == "completed" &&
                            phase == phases[^1] && IsBusy(state)) status = "waiting";
                        result.Add(new(new(id, phaseID, "agent", SummaryText(DockingSessions.Label(item), 120) ?? "子任务", status, item.Agent?.Operation),
                            item, item.Agent?.Assignment));
                        foreach (var child in nested[item.ID!]) AddRun(child, id);
                    }
                }
            }
        }
        return result;

        void Incoming(string turn, FleetOrigin from, string? text, string? status, WebRound? message = null)
        {
            if (result.Count + 2 > NodeLimit) return;
            var key = turn + "/received";
            var op = from.Lookup == null ? "FleetReceive" : "FleetLookup";
            var summary = SummaryText(text, 96);
            result.Add(new(new(key, "root", "run", summary ?? "Fleet", status, op, from.SessionID),
                Assignment: text, Incoming: message));
            result.Add(new(new(key + "/from", key, "fleet", SummaryText(from.Name, 120) ?? "Fleet", status, op, from.SessionID, summary, turn),
                Assignment: text, Incoming: message));
        }

        void Outgoing(string turn, IReadOnlyList<FleetDelivery> rows, bool live)
        {
            if (result.Count + 2 > NodeLimit) return;
            var key = turn + "/sent";
            string? State(FleetDelivery row) => row.Awaiting ? row.Status : Status(row.Status, live);
            var states = rows.Select(State).ToArray();
            var status = states.FirstOrDefault(IsBusy) ?? states.FirstOrDefault(s => s != "completed") ?? "completed";
            var only = rows.Count == 1 ? rows[0] : null;
            var shared = rows.All(r => r.Task == rows[0].Task) ? rows[0].Task : null;
            result.Add(new(new(key, "root", "run", SummaryText(shared, 96) ?? "Fleet", status,
                only?.Lookup != null ? "FleetLookup" : "FleetSend", only?.SessionID),
                Assignment: shared, Reply: only?.Result));
            foreach (var row in rows)
            {
                if (result.Count >= NodeLimit) break;
                var title = row.Via != null ? $"{row.Via.Name} → {row.Name}" :
                    row.Lookup != null ? $"{row.Name} → {row.Lookup}" : row.Name;
                result.Add(new(new(key + "/" + row.TurnID, key, "fleet", SummaryText(title, 120) ?? "Fleet", State(row),
                    row.Lookup != null ? "FleetLookup" : "FleetSend", row.SessionID, SummaryText(row.Task, 96), row.TurnID),
                    Assignment: row.Task, Reply: row.Result));
            }
        }
    }

    public static object Detail(Row row) => new
    {
        assignment = Limit(row.Assignment, 8192),
        output = Limit(row.Incoming != null ? WebItem.Answer(row.Incoming.Items) : row.Reply ?? row.Item?.Detail ?? row.Item?.ToolOutput, 65536),
        provider = row.Item?.Agent?.Execution?.Provider,
        model = row.Item?.Agent?.Execution?.Model,
    };

    internal static bool IsBusy(string? status) => status is "running" or "waiting" or "queued" or "approved";
    private static string? Status(string? status, bool live) => !live && IsBusy(status) ? "interrupted" : status;
    internal static string? SummaryText(string? value, int limit) => Limit(value, limit)?.ReplaceLineEndings(" ");
    private static string? Limit(string? value, int limit) => value is { Length: > 0 } ? value.Length <= limit ? value :
        value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + "…" : null;
}
