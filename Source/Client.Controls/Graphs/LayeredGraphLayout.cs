using Avalonia;

namespace Heron.ClientControls.Graphs;

/// <summary>Zero-based endpoints in the caller's declaration order.</summary>
public readonly record struct GraphEdge(int From, int To, bool Conditional = false);

/// <summary>Horizontal dependency layers. Keeps independent components separate and parallel branches aligned.</summary>
public static class LayeredGraphLayout
{
    public static Rect[] Arrange(int count, IReadOnlyList<GraphEdge> edges, Size nodeSize,
        double columnGap = 64, double rowGap = 26)
    {
        var rects = new Rect[count];
        var inputs = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        var outputs = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        foreach (var edge in edges)
        {
            inputs[edge.To].Add(edge.From);
            outputs[edge.From].Add(edge.To);
        }

        var rank = new int[count];
        var pending = inputs.Select(list => list.Count).ToArray();
        var ready = new Queue<int>(Enumerable.Range(0, count).Where(i => pending[i] == 0));
        var placed = new bool[count];
        int next = 0;
        while (true)
        {
            if (!ready.TryDequeue(out int node))
            {
                // A historical cycle still has to render. Break it at the first remaining node.
                while (next < count && placed[next]) ++next;
                if (next == count) break;
                node = next;
            }
            placed[node] = true;
            foreach (int child in outputs[node])
            {
                if (placed[child]) continue;
                rank[child] = Math.Max(rank[child], rank[node] + 1);
                if (--pending[child] == 0) ready.Enqueue(child);
            }
        }

        double top = 0;
        var seen = new bool[count];
        var row = new double[count];
        for (int root = 0; root < count; ++root)
        {
            if (seen[root]) continue;
            var component = new List<int> { root };
            seen[root] = true;
            for (int i = 0; i < component.Count; ++i)
            {
                int id = component[i];
                foreach (int neighbor in inputs[id].Concat(outputs[id]))
                    if (!seen[neighbor])
                    {
                        seen[neighbor] = true;
                        component.Add(neighbor);
                    }
            }
            var layers = component.GroupBy(i => rank[i]).OrderBy(g => g.Key)
                .Select(g => g.Order().ToArray()).ToArray();
            foreach (var layer in layers)
                for (int i = 0; i < layer.Length; ++i) row[layer[i]] = i - (layer.Length - 1) / 2.0;

            // Pull siblings toward their parents and joins toward their inputs. Pack
            // colliding rows into a centered block instead of pushing the entire flow down.
            for (int pass = 0; pass < 3; ++pass)
            {
                for (int i = 1; i < layers.Length; ++i) Align(layers[i], inputs);
                for (int i = layers.Length - 2; i >= 0; --i) Align(layers[i], outputs);
            }
            double min = component.Min(i => row[i]);
            foreach (int id in component)
                rects[id] = new Rect(rank[id] * (nodeSize.Width + columnGap),
                    top + (row[id] - min) * (nodeSize.Height + rowGap), nodeSize.Width, nodeSize.Height);
            top = component.Max(i => rects[i].Bottom) + 2 * rowGap;
        }
        return rects;

        void Align(int[] layer, List<int>[] neighbors)
        {
            double Target(int id) => neighbors[id].Count > 0 ? neighbors[id].Average(i => row[i]) : row[id];
            if (layer.Length == 1)
            {
                row[layer[0]] = Target(layer[0]);
                return;
            }
            var ordered = layer.Select(i => (Id: i, Center: Target(i))).OrderBy(n => n.Center).ThenBy(n => n.Id).ToArray();
            var groups = new Stack<(int Start, int Count, double Offset)>();
            for (int i = 0; i < ordered.Length; ++i)
            {
                double offset = ordered[i].Center - i;
                int size = 1;
                while (groups.TryPeek(out var left) && left.Offset > offset)
                {
                    groups.Pop();
                    offset = (left.Offset * left.Count + offset * size) / (left.Count + size);
                    size += left.Count;
                }
                groups.Push((i + 1 - size, size, offset));
            }
            foreach (var group in groups)
            for (int i = group.Start; i < group.Start + group.Count; ++i)
                row[ordered[i].Id] = i + group.Offset;
        }
    }
}
