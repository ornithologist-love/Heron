using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Heron.ClientControls.Graphs;
using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class AIOrchestrationViewTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void StageEdgesOnlyJoinAdjacentRecordedRoundsWithinOneRun()
    {
        AIOrchestrationNode[] nodes =
        [
            new("root", null, "main", "Main", null, null),
            new("run", "root", "run", "Group", null, null),
            new("one", "run", "phase", "First", null, null),
            new("a", "one", "agent", "A", null, null),
            new("b", "one", "agent", "B", null, null),
            new("two", "run", "phase", "Second", null, null),
            new("three", "run", "phase", "Third", null, null),
            new("other", "root", "run", "Independent", null, null),
            new("other-one", "other", "phase", "First", null, null),
        ];
        var plan = AIOrchestrationStages.Plan(nodes, nodes);
        Assert.Equal(["one"], plan["two"].DependsOn);
        Assert.Equal(["two"], plan["three"].DependsOn);
        Assert.All(new[] { "a", "b", "one", "other", "other-one" }, key => Assert.Empty(plan[key].DependsOn));
        var filtered = AIOrchestrationStages.Plan(nodes, nodes.Where(node => node.ID != "two").ToArray());
        Assert.Empty(filtered["three"].DependsOn);
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void StatusRefreshKeepsStageControlsAndSelection()
    {
        HeadlessAppSupport.EnsureInitialized();
        var stages = new AIOrchestrationStages();
        AIOrchestrationNode[] nodes = [new("root", null, "main", "Main", null, null), new("run", "root", "run", "Task", "running", null)];
        stages.Rebuild(nodes, nodes, _ => { }, resetView: true);
        var window = new Window { Content = stages, Width = 500, Height = 360 };
        window.Show();
        try
        {
            window.UpdateLayout();
            stages.Update(nodes[1]);
            stages.Select("run");
            var selected = Assert.Single(stages.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("selected"));
            stages.Update(nodes[1] with { Status = "completed" });
            Assert.Same(selected, Assert.Single(stages.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("selected")));
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void StageStatusUsesTheWholeRoundRatherThanVisibleWorkers()
    {
        var done = new AIOrchestrationNode("a", "round", "agent", "A", "completed", null);
        Assert.Equal("completed", AIOrchestrationStages.PhaseStatus([done]));
        Assert.Equal("running", AIOrchestrationStages.PhaseStatus([done, done with { Status = "running" }]));
        Assert.Equal("failed", AIOrchestrationStages.PhaseStatus([done, done with { Status = "failed" }]));
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void FilterKeepsAncestorChainAndIgnoresCollapseOnlyWhileFiltering()
    {
        AIOrchestrationNode[] nodes =
        [
            new("root", null, "main", "Main", null, null),
            new("run", "root", "run", "Group", "running", "GroupChat"),
            new("phase", "run", "phase", "Phase", null, "GroupChat"),
            new("a", "phase", "agent", "Review shaders", "failed", "GroupChat"),
            new("b", "phase", "agent", "Review assets", "completed", "GroupChat"),
            new("c", "run", "agent", "Build shaders", "waiting", "GroupChat"),
        ];
        var collapsed = new HashSet<string> { "run" };
        var filtered = AIOrchestrationProjection.Filter(nodes, " SHADERS ", AIOrchestrationFilter.Issues, collapsed);
        Assert.Equal(new[] { "root", "run", "phase", "a" }, filtered.Graph.Select(n => n.ID));
        Assert.Equal(filtered.Graph, filtered.Tree.Select(row => row.Node));
        Assert.Equal(1, filtered.MatchCount);
        var normal = AIOrchestrationProjection.Filter(nodes, null, AIOrchestrationFilter.All, collapsed);
        Assert.Equal(nodes, normal.Graph);
        Assert.Equal(new[] { "root", "run" }, normal.Tree.Select(r => r.Node.ID));
        Assert.True(normal.Tree[^1].IsCollapsed);
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void TreeTemplateAcceptsARecycledContainerWithNoContent()
    {
        HeadlessAppSupport.EnsureInitialized();
        var template = AIOrchestrationView.TreeTemplate(_ => { });
        Assert.Null(template.Build(null));
        Assert.NotNull(template.Build(new AIOrchestrationProjection.Row(new("id", null, "agent", "Task", null, null), 0, false, false)));
    }

    [Fact]
    [Anchor("Docs/client-controls.md#图画布")]
    public void LiveGraphCanPreserveManualTransformWhenItsExtentChanges()
    {
        HeadlessAppSupport.EnsureInitialized();
        var graph = new NodeGraphCanvas { PreserveViewportOnUpdate = true };
        var window = new Window { Width = 540, Height = 320, Content = graph };
        window.Show();
        try
        {
            var size = new Size(160, 50);
            graph.SetGraph([new Border(), new Border()], [new(0, 1)], size);
            window.UpdateLayout();
            graph.Zoom(1.6);
            var before = ((MatrixTransform)graph.Child!.RenderTransform!).Matrix;
            graph.SetGraph([new Border(), new Border(), new Border()], [new(0, 1), new(1, 2)], size);
            window.UpdateLayout();
            Assert.Equal(before, ((MatrixTransform)graph.Child!.RenderTransform!).Matrix);
            graph.Fit();
            Assert.NotEqual(before, ((MatrixTransform)graph.Child!.RenderTransform!).Matrix);
        }
        finally { window.Close(); }
    }
}
