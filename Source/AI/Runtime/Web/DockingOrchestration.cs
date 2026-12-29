// The desktop graph is a read-only projection of recorded orchestration. It
// neither reconstructs an executor nor accepts commands from a graph node.
internal static class DockingOrchestration
{
    private const int NodeLimit = 180;
    internal sealed record Node(string ID, string? ParentID, string Kind, string Title, string? Status, string? Operation);
    internal sealed record Row(Node Summary, WebItem? Item = null, string? Assignment = null);

    public static IReadOnlyList<Row> Project(ChatDocument document, bool active)
    {
        var result = new List<Row> { new(new("root", null, "main", SummaryText(document.Title, 120) ?? "主会话", active ? "running" : null, null)) };
        for (var roundIndex = document.Rounds.Count - 1; roundIndex >= 0 && result.Count < NodeLimit; roundIndex--)
        {
            var round = document.Rounds[roundIndex];
            var live = active && roundIndex == document.Rounds.Count - 1 && round.Status == "running";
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
    }

    public static object Detail(Row row) => new
    {
        assignment = Limit(row.Assignment, 8192),
        output = Limit(row.Item?.Detail ?? row.Item?.ToolOutput, 65536),
        provider = row.Item?.Agent?.Execution?.Provider,
        model = row.Item?.Agent?.Execution?.Model,
    };

    private static bool IsBusy(string? status) => status is "running" or "waiting" or "approved";
    private static string? Status(string? status, bool live) => !live && IsBusy(status) ? "interrupted" : status;
    private static string? SummaryText(string? value, int limit) => Limit(value, limit)?.ReplaceLineEndings(" ");
    private static string? Limit(string? value, int limit) => value is { Length: > 0 } ? value.Length <= limit ? value :
        value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + "…" : null;
}
