using System;
using System.Collections.Generic;
using System.Linq;
using Heron.ClientControls.Graphs;

namespace Heron.Pregel.Avalonia.ViewModels;

internal sealed record AutomationFlowNode(AutomationStepItemViewModel Step, string Tag)
{
    public bool HasTag => Tag.Length != 0;
}

/// <summary>Projects one navigation level. A stage exposes its ordinary entries and exits,
/// while subflows remain intact so their original commands and log paths still work.</summary>
internal sealed class AutomationFlowGraph
{
    private sealed record Ports(int[] Entries, int[] Exits);
    private readonly HashSet<(int, int)> _connected = [];
    public List<AutomationFlowNode> Nodes { get; } = [];
    public List<GraphEdge> Edges { get; } = [];

    public AutomationFlowGraph(IReadOnlyList<AutomationStepItemViewModel> steps) => Expand(steps, "");

    private Ports Expand(IReadOnlyList<AutomationStepItemViewModel> steps, string stage)
    {
        // Keys are local to a group. Endpoints use indexes in the flattened list, so
        // similarly named steps in different stages cannot share a wire or selection.
        var ports = new Dictionary<string, Ports>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (step.IsStage && step.HasChildren)
            {
                ports[step.Key] = Expand(step.Children, step.Title);
                continue;
            }
            int id = Nodes.Count;
            string tag = step.IsRecovery ? "失败恢复" : stage.Length != 0 ? stage : step.IsFinally ? "收尾" : "";
            Nodes.Add(new(step, tag));
            ports[step.Key] = new([id], [id]);
        }

        var entries = new List<int>();
        var predecessors = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < steps.Count; ++i)
        {
            var step = steps[i];
            // Use the same finally and implicit-sequence rules as the stage view.
            IGraphItem item = step;
            var parents = item.DependsOn ?? (i == 0 ? [] : [steps[i - 1].Key]);
            var target = ports[step.Key];
            bool hasParent = false;
            foreach (var key in parents)
            {
                if (!ports.TryGetValue(key, out var source)) continue;
                hasParent = true;
                if (!step.IsRecovery) predecessors.Add(key);
                Connect(source, target, false);
            }
            foreach (var key in item.ConditionalSources)
                if (ports.TryGetValue(key, out var source)) Connect(source, target, true);
            if (!step.IsRecovery && !hasParent) entries.AddRange(target.Entries);
        }
        var exits = steps.Where(s => !s.IsRecovery && !predecessors.Contains(s.Key))
            .SelectMany(s => ports[s.Key].Exits).ToArray();
        return new(entries.ToArray(), exits);
    }

    private void Connect(Ports source, Ports target, bool conditional)
    {
        foreach (var from in source.Exits)
        foreach (var to in target.Entries)
            if (from != to && _connected.Add((from, to))) Edges.Add(new(from, to, conditional));
    }
}
