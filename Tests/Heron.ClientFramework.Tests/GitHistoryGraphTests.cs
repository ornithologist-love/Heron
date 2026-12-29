using Heron.ClientControls.Files;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class GitHistoryGraphTests
{
    [Fact]
    [Anchor("Docs/client-controls.md#git-history")]
    public void BothParentsOfAMergeReachTheirCommitNodes()
    {
        var rows = GitHistoryGraph.Layout([
            new("merge", ["left", "right"]), new("left", ["root"]), new("right", ["root"]), new("root", []),
        ]);
        var mergeEdges = rows[0].Edges.Where(edge => edge.Part == GitGraphEdgePart.Bottom).ToArray();
        Assert.Equal(2, mergeEdges.Length);
        Assert.NotEqual(mergeEdges[0].ToLane, mergeEdges[1].ToLane);
        Assert.Contains(rows[1].Edges, edge => edge.Part == GitGraphEdgePart.Top && edge.FromLane == mergeEdges[0].ToLane);
        Assert.Contains(rows[2].Edges, edge => edge.Part == GitGraphEdgePart.Top && edge.Color == mergeEdges[1].Color);
        Assert.All(rows[3].Edges, edge => Assert.Equal(rows[3].Lane, edge.ToLane));
    }
}
