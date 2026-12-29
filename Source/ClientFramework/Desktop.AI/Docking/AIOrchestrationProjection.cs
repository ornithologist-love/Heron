namespace Heron.ClientFramework.AI;

internal sealed record AIOrchestrationNode(string ID, string? ParentID, string Kind, string Title, string? Status, string? Operation)
{
    public bool IsBusy => Status is "running" or "waiting" or "approved";
    public bool HasIssue => Status is "failed" or "interrupted" or "cancelled" or "rejected" or "denied";
}

internal enum AIOrchestrationFilter { All, Active, Issues }

internal static class AIOrchestrationProjection
{
    internal sealed record Row(AIOrchestrationNode Node, int Depth, bool HasChildren, bool IsCollapsed)
    {
        public override string ToString() => Node.Title;
    }
    internal sealed record Result(AIOrchestrationNode[] Graph, Row[] Tree, int MatchCount);

    // Runtime snapshots are parent-before-child. Reverse traversal can retain all
    // ancestors in a single pass without adding unrelated siblings to the result.
    public static Result Filter(AIOrchestrationNode[] nodes, string? query, AIOrchestrationFilter filter, IReadOnlySet<string> collapsed)
    {
        query = query?.Trim();
        var searching = !string.IsNullOrEmpty(query) || filter != AIOrchestrationFilter.All;
        var included = new HashSet<string>(StringComparer.Ordinal);
        var matches = 0;
        for (var i = nodes.Length - 1; i >= 0; i--)
        {
            var node = nodes[i];
            var match = node.Kind != "main" && (filter switch
            {
                AIOrchestrationFilter.Active => node.IsBusy,
                AIOrchestrationFilter.Issues => node.HasIssue,
                _ => true,
            }) && (string.IsNullOrEmpty(query) || node.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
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
