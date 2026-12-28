#if HERON_EMBED_GRAPH_ROW_PACKING
namespace Heron.Embedded.Graphs;
#else
namespace Heron.ClientControls.Graphs;
#endif

/// <summary>Packs ordered intervals near their preferred centers without overlap.</summary>
#if HERON_EMBED_GRAPH_ROW_PACKING
internal
#else
public
#endif
static class GraphRowPacking
{
    /// <summary>Centers and sizes share declaration order. Each adjacent pair has at least <paramref name="gap"/> between their edges.</summary>
    public static double[] Pack(ReadOnlySpan<double> preferredCenters, ReadOnlySpan<double> sizes, double gap)
    {
        if (preferredCenters.Length != sizes.Length) throw new ArgumentException("Centers and sizes must have the same length.");
        var centers = new double[sizes.Length];
        var groups = new Stack<(int Start, int Count, double Offset)>();
        double edge = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            centers[i] = edge + sizes[i] / 2;
            edge += sizes[i] + gap;
            double offset = preferredCenters[i] - centers[i];
            int size = 1;
            // Pool adjacent violations: shrink a colliding block toward its preferred position
            // instead of pushing every subsequent interval to one side.
            while (groups.TryPeek(out var left) && left.Offset > offset)
            {
                groups.Pop();
                offset = (left.Offset * left.Count + offset * size) / (left.Count + size);
                size += left.Count;
            }
            groups.Push((i + 1 - size, size, offset));
        }
        foreach (var group in groups)
            for (int i = group.Start; i < group.Start + group.Count; i++)
                centers[i] += group.Offset;
        return centers;
    }
}
