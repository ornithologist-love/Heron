using global::Avalonia;
using Heron.ClientControls.Graphs;
using Heron.Pregel.Automation;
using Heron.Pregel.Avalonia.ViewModels;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

public sealed class AutomationFlowGraphTests
{
    [Fact, Anchor("Docs/pregel-avalonia.md#阶段与节点图")]
    public void StageBoundariesConnectOnlyOrdinaryPortsAndPreserveScopedSteps()
    {
        static AutomationStepRecord Step(string key, params string[] parents) =>
            new() { Key = key, Title = key, DependsOn = parents };

        var group = new AutomationStepItemViewModel(Step("group", "start") with
        {
            IsStage = true,
            Children =
            [
                Step("x"), Step("y"), Step("z", "x", "y"),
                Step("recover") with { IsRecovery = true, RecoveryFrom = ["y"] }
            ]
        });
        var next = new AutomationStepItemViewModel(Step("next") with
        {
            IsStage = true, DependsOn = null,
            Children = [Step("x") with { Children = [Step("inside")] }]
        });
        var graph = new AutomationFlowGraph(
        [
            new(Step("start")), group, next,
            new(Step("finish") with { IsFinally = true, RecoveryFrom = ["start", "group", "next"] })
        ]);

        Assert.Equal(7, graph.Nodes.Count);
        Assert.Same(group.Children[0], graph.Nodes[1].Step);
        Assert.Same(next.Children[0], graph.Nodes[5].Step);
        Assert.True(graph.Nodes[5].Step.CanOpenSubgraph);
        GraphEdge[] expected = [new(0, 1), new(0, 2), new(1, 3), new(2, 3), new(2, 4, true), new(3, 5), new(5, 6)];
        Assert.Equal(expected.Length, graph.Edges.Count);
        Assert.True(expected.ToHashSet().SetEquals(graph.Edges));
    }

    [Fact, Anchor("Docs/client-controls.md#图画布")]
    public void LayersKeepParallelBranchesAndDisconnectedCyclesApart()
    {
        GraphEdge[] dag = [new(0, 1), new(0, 2), new(1, 3), new(2, 3), new(2, 4, true)];
        var boxes = LayeredGraphLayout.Arrange(8, [.. dag, new(5, 6), new(6, 5)], new Size(120, 60));

        Assert.Equal(8, boxes.Length);
        Assert.All(dag, edge => Assert.True(boxes[edge.From].Right < boxes[edge.To].Left));
        Assert.Equal(boxes[1].Left, boxes[2].Left);
        for (int i = 0; i < boxes.Length; ++i)
        for (int j = i + 1; j < boxes.Length; ++j)
            Assert.False(boxes[i].Intersects(boxes[j]));
    }
    [Fact, Anchor("Docs/client-controls.md#图画布")]
    public void RowPackingKeepsOrderAndSeparatesUnequalIntervals()
    {
        double[] sizes = [20, 100, 40];
        var result = GraphRowPacking.Pack([0, 10, 200], sizes, 12);
        Assert.True(result[1] - result[0] >= 72);
        Assert.Equal(200, result[2]);
        Assert.Equal(new double[] { 0, 90, 200 }, GraphRowPacking.Pack([0, 90, 200], sizes, 12));
    }
}
