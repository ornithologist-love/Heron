namespace Heron.ClientFramework.AI;

internal sealed record AIOrchestrationNode(string ID, string? ParentID, string Kind, string Title, string? Status, string? Operation, string? SessionID = null, string? Summary = null)
{
    // A global selection is namespaced by its owner. SessionID can be the peer.
    public string? OwnerID { get; init; }
    public string? DetailID { get; init; }
    public string? DeliveryID { get; init; }
    public bool IsFleet => Kind == "fleet" || Operation is "FleetSend" or "FleetReceive" or "FleetLookup";
    public bool IsBusy => Status is "running" or "waiting" or "approved" or "queued";
    public bool HasIssue => Status is "failed" or "interrupted" or "cancelled" or "rejected" or "denied" or "busy";
}

internal enum AIOrchestrationFilter { All, Active, Issues }
internal enum AIOrchestrationSource { All, Subagent, Fleet }

internal static class AIOrchestrationProjection
{
    internal sealed record Row(AIOrchestrationNode Node, int Depth, bool HasChildren, bool IsCollapsed)
    {
        public override string ToString() => Node.Title;
    }
    internal sealed record Result(AIOrchestrationNode[] Graph, Row[] Tree, int MatchCount);

    // Runtime snapshots are parent-before-child. Reverse traversal can retain all
    // ancestors in a single pass without adding unrelated siblings to the result.
    public static Result Filter(AIOrchestrationNode[] nodes, string? query, AIOrchestrationFilter filter, IReadOnlySet<string> collapsed,
        AIOrchestrationSource source = AIOrchestrationSource.All)
    {
        query = query?.Trim();
        var searching = !string.IsNullOrEmpty(query) || filter != AIOrchestrationFilter.All || source != AIOrchestrationSource.All;
        var included = new HashSet<string>(StringComparer.Ordinal);
        var matches = 0;
        for (var i = nodes.Length - 1; i >= 0; i--)
        {
            var node = nodes[i];
            var matchesSource = source == AIOrchestrationSource.All || node.IsFleet == (source == AIOrchestrationSource.Fleet);
            // Count the actual recipients and workers. The run and phase are only their ancestry.
            var match = node.Kind is "agent" or "fleet" && matchesSource && (filter switch
            {
                AIOrchestrationFilter.Active => node.IsBusy,
                AIOrchestrationFilter.Issues => node.HasIssue,
                _ => true,
            }) && (string.IsNullOrEmpty(query) || node.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || node.Summary?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || node.Operation?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
            if (match) matches++;
            if (match || !searching || included.Contains(node.ID))
            {
                included.Add(node.ID);
                if (node.ParentID != null) included.Add(node.ParentID);
            }
        }

        var graph = searching ? nodes.Where(node => included.Contains(node.ID)).ToArray() : nodes;
        var parents = graph.Select(n => n.ParentID).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<Row>(graph.Length);
        foreach (var node in graph)
        {
            var parent = node.ParentID;
            if (parent != null && (hidden.Contains(parent) || !searching && collapsed.Contains(parent)))
            {
                hidden.Add(node.ID);
                continue;
            }
            var depth = parent != null && depths.TryGetValue(parent, out var level) ? level + 1 : 0;
            depths[node.ID] = depth;
            rows.Add(new(node, depth, !searching && parents.Contains(node.ID), !searching && collapsed.Contains(node.ID)));
        }
        return new(graph, [.. rows], matches);
    }
}
