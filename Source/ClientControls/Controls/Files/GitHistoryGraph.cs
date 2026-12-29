namespace Heron.ClientControls.Files;

public sealed record GitHistoryNode(string Hash, IReadOnlyList<string> Parents);

/// <summary>Lane allocation adapted from HeronSourceControl Core/src/graph.rs.</summary>
public static class GitHistoryGraph
{
    private sealed record Lane(string Target, int Color);

    public static IReadOnlyList<GitGraphRow> Layout(IEnumerable<GitHistoryNode> commits)
    {
        var rows = new List<GitGraphRow>();
        var lanes = new List<Lane>();
        var nextColor = 0;
        foreach (var commit in commits)
        {
            var incoming = Enumerable.Range(0, lanes.Count).Where(i => lanes[i].Target == commit.Hash).ToHashSet();
            var node = incoming.Count == 0 ? lanes.Count : incoming.Min();
            var color = incoming.Count == 0 ? nextColor++ : lanes[node].Color;
            var edges = incoming.Select(i => new GitGraphEdge(i, node, GitGraphEdgePart.Top, lanes[i].Color)).ToList();
            var next = lanes.Select((lane, i) => incoming.Contains(i) ? null : lane).ToList();
            if (node == next.Count) next.Add(null);
            var parents = new List<(int Slot, int Color)>();
            for (var index = 0; index < commit.Parents.Count; index++)
            {
                var parent = commit.Parents[index];
                var slot = next.FindIndex(lane => lane?.Target == parent);
                if (slot >= 0) { parents.Add((slot, color)); continue; }
                if (index == 0 && next[node] == null)
                {
                    next[node] = new(parent, color);
                    parents.Add((node, color));
                    continue;
                }
                slot = node + 1;
                while (slot < next.Count && next[slot] != null) slot++;
                if (slot == next.Count) next.Add(null);
                var allocated = nextColor++;
                next[slot] = new(parent, allocated);
                parents.Add((slot, allocated));
            }
            var compacted = new int[next.Count];
            var count = 0;
            for (var i = 0; i < next.Count; i++) { compacted[i] = count; if (next[i] != null) count++; }
            for (var i = 0; i < lanes.Count; i++)
                if (!incoming.Contains(i)) edges.Add(new(i, compacted[i], GitGraphEdgePart.Full, lanes[i].Color));
            edges.AddRange(parents.Select(parent => new GitGraphEdge(node, compacted[parent.Slot], GitGraphEdgePart.Bottom, parent.Color)));
            rows.Add(new(node, color, edges, Math.Max(Math.Max(lanes.Count, count), node + 1)));
            lanes = next.OfType<Lane>().ToList();
        }
        return rows;
    }
}
