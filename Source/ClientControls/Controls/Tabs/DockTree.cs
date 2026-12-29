using System.Text.Json.Serialization;

namespace Heron.ClientControls.Tabs;

public enum DockDropZone { Left, Right, Up, Down, Center }

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DockLeaf), "leaf")]
[JsonDerivedType(typeof(DockSplit), "split")]
public abstract record DockNode(string Id);

public sealed record DockLeaf(string Id, IReadOnlyList<string> Tabs, string? Active)
    : DockNode(Id);

public sealed record DockSplit(string Id, bool Horizontal, IReadOnlyList<double> Sizes, IReadOnlyList<DockNode> Children)
    : DockNode(Id);

public sealed record DockFloat(string Id, double X, double Y, double Width, double Height, DockNode Tree);

/// <summary>Generic dock layout. The host owns tab contents, windows and persistence.</summary>
public sealed class DockTree
{
    private int _seq = 1;

    public DockNode Root { get; set; } = EmptyLeaf("root");
    public List<DockFloat> Floats { get; } = [];


    public static DockLeaf EmptyLeaf(string id) => new(id, [], null);

    public string NextId(string prefix) => prefix + ":" + _seq++;

    public int Seq => _seq;

    public void Seed(int min)
    {
        if (min > _seq) _seq = min;
    }

    public IEnumerable<DockLeaf> AllLeaves() => Leaves(Root).Concat(Floats.SelectMany(item => Leaves(item.Tree)));

    public DockLeaf? FindLeaf(string paneId) => AllLeaves().FirstOrDefault(leaf => leaf.Id == paneId);

    public DockLeaf? FindLeafWithTab(string tabId) => AllLeaves().FirstOrDefault(leaf => leaf.Tabs.Contains(tabId));

    public DockFloat? FindFloatWithTab(string tabId) =>
        Floats.FirstOrDefault(item => Leaves(item.Tree).Any(leaf => leaf.Tabs.Contains(tabId)));

    public DockLeaf? LastLeaf() =>
        Leaves(Root).LastOrDefault() ??
        Floats.SelectMany(item => Leaves(item.Tree)).LastOrDefault();

    public void OpenTab(string tabId, string? paneId = null)
    {
        if (FindLeafWithTab(tabId) is { } existing)
        {
            Activate(existing.Id, tabId);
            return;
        }

        var target = (paneId != null ? FindLeaf(paneId) : null) ?? LastLeaf();
        if (target == null)
        {
            Root = new DockLeaf(NextId("pane"), [tabId], tabId);
            return;
        }

        ReplaceLeaf(target.Id, leaf => leaf with { Tabs = leaf.Tabs.Append(tabId).ToArray(), Active = tabId });
    }

    public void Activate(string paneId, string tabId)
    {
        ReplaceLeaf(paneId, leaf => leaf.Tabs.Contains(tabId) ? leaf with { Active = tabId } : leaf);
    }

    public void CloseTab(string tabId)
    {
        var leaf = FindLeafWithTab(tabId);
        if (leaf == null) return;
        var tabs = leaf.Tabs.Where(id => id != tabId).ToArray();
        var active = leaf.Active == tabId ? tabs.LastOrDefault() : leaf.Active;
        ReplaceLeaf(leaf.Id, _ => leaf with { Tabs = tabs, Active = active });
        // Keep the last main pane (and its mounted native controls) when it becomes empty.
        if (leaf.Id != Root.Id) Prune();
    }

    public void MoveTab(string tabId, string targetPaneId, DockDropZone zone, int? index = null)
    {
        var source = FindLeafWithTab(tabId);
        var target = FindLeaf(targetPaneId);
        if (source == null || target == null) return;
        if (source.Id == target.Id && zone == DockDropZone.Center)
        {
            if (index == null) return;
            Reorder(source.Id, tabId, index.Value);
            return;
        }

        DetachTab(tabId);
        target = FindLeaf(targetPaneId);
        if (target == null)
        {
            OpenTab(tabId);
            return;
        }
        if (zone == DockDropZone.Center)
        {
            var tabs = target.Tabs.ToList();
            var insert = Math.Clamp(index ?? tabs.Count, 0, tabs.Count);
            tabs.Insert(insert, tabId);
            ReplaceLeaf(target.Id, leaf => leaf with { Tabs = tabs, Active = tabId });
            Prune();
            return;
        }

        InsertTabBeside(target.Id, tabId, zone);
        Prune();
    }

    private void DetachTab(string tabId)
    {
        var leaf = FindLeafWithTab(tabId);
        if (leaf == null) return;
        var tabs = leaf.Tabs.Where(id => id != tabId).ToArray();
        var active = leaf.Active == tabId ? tabs.LastOrDefault() : leaf.Active;
        ReplaceLeaf(leaf.Id, _ => leaf with { Tabs = tabs, Active = active });
    }

    public DockFloat TearOff(string tabId, double x, double y, double width = 560, double height = 420)
    {
        CloseTab(tabId);
        var leaf = new DockLeaf(NextId("pane"), [tabId], tabId);
        var window = new DockFloat(NextId("float"), x, y, width, height, leaf);
        Floats.Add(window);
        return window;
    }

    public void DockFloat(string floatId, string targetPaneId, DockDropZone zone)
    {
        var window = Floats.FirstOrDefault(item => item.Id == floatId);
        if (window == null) return;
        var tabs = Leaves(window.Tree).SelectMany(leaf => leaf.Tabs).ToArray();
        foreach (var tabId in tabs)
            MoveTab(tabId, targetPaneId, zone);
    }

    public void Resize(string splitId, int index, double delta)
    {
        Root = ResizeSplit(Root, splitId, index, delta);
        for (var i = 0; i < Floats.Count; i++)
            Floats[i] = Floats[i] with { Tree = ResizeSplit(Floats[i].Tree, splitId, index, delta) };
    }

    public void UpdateFloatBounds(string floatId, double x, double y, double width, double height)
    {
        var index = Floats.FindIndex(item => item.Id == floatId);
        if (index < 0) return;
        Floats[index] = Floats[index] with { X = x, Y = y, Width = width, Height = height };
    }

    public void Reorder(string paneId, string tabId, int index)
    {
        ReplaceLeaf(paneId, leaf =>
        {
            var tabs = leaf.Tabs.ToList();
            var from = tabs.IndexOf(tabId);
            if (from < 0) return leaf;
            tabs.RemoveAt(from);
            tabs.Insert(Math.Clamp(index, 0, tabs.Count), tabId);
            return leaf with { Tabs = tabs };
        });
    }

    private void InsertTabBeside(string paneId, string tabId, DockDropZone zone)
    {
        Root = InsertBeside(Root, paneId, tabId, zone);
        for (var i = 0; i < Floats.Count; i++)
            Floats[i] = Floats[i] with { Tree = InsertBeside(Floats[i].Tree, paneId, tabId, zone) };
    }

    private DockNode InsertBeside(DockNode node, string paneId, string tabId, DockDropZone zone)
    {
        if (node is DockLeaf leaf)
        {
            if (leaf.Id != paneId) return leaf;
            var fresh = new DockLeaf(NextId("pane"), [tabId], tabId);
            var horizontal = zone is DockDropZone.Left or DockDropZone.Right;
            var front = zone is DockDropZone.Left or DockDropZone.Up;
            return new DockSplit(NextId("split"), horizontal, [0.5, 0.5], front ? [fresh, leaf] : [leaf, fresh]);
        }

        if (node is not DockSplit split) return node;
        return split with { Children = split.Children.Select(child => InsertBeside(child, paneId, tabId, zone)).ToArray() };
    }

    private void ReplaceLeaf(string paneId, Func<DockLeaf, DockLeaf> visit)
    {
        Root = MapLeaf(Root, paneId, visit);
        for (var i = 0; i < Floats.Count; i++)
            Floats[i] = Floats[i] with { Tree = MapLeaf(Floats[i].Tree, paneId, visit) };
    }

    private static DockNode MapLeaf(DockNode node, string paneId, Func<DockLeaf, DockLeaf> visit)
    {
        if (node is DockLeaf leaf) return leaf.Id == paneId ? visit(leaf) : leaf;
        if (node is not DockSplit split) return node;
        return split with { Children = split.Children.Select(child => MapLeaf(child, paneId, visit)).ToArray() };
    }

    private void Prune()
    {
        Root = PruneNode(Root) ?? EmptyLeaf(NextId("pane"));
        for (var i = Floats.Count - 1; i >= 0; i--)
        {
            var tree = PruneNode(Floats[i].Tree);
            if (tree == null) Floats.RemoveAt(i);
            else Floats[i] = Floats[i] with { Tree = tree };
        }
    }

    private static DockNode? PruneNode(DockNode node)
    {
        if (node is DockLeaf leaf)
            return leaf.Tabs.Count > 0 ? leaf : null;
        if (node is not DockSplit split) return node;
        var children = new List<DockNode>();
        var sizes = new List<double>();
        for (var i = 0; i < split.Children.Count; i++)
        {
            var child = PruneNode(split.Children[i]);
            if (child == null) continue;
            children.Add(child);
            sizes.Add(i < split.Sizes.Count ? split.Sizes[i] : 1);
        }
        if (children.Count == 0) return null;
        if (children.Count == 1) return children[0];
        var total = sizes.Sum();
        if (total <= 0) total = children.Count;
        return split with { Children = children, Sizes = sizes.Select(size => size / total).ToArray() };
    }

    private static DockNode ResizeSplit(DockNode node, string splitId, int index, double delta)
    {
        if (node is DockLeaf) return node;
        if (node is not DockSplit split) return node;
        if (split.Id == splitId && index >= 0 && index + 1 < split.Sizes.Count)
        {
            var sizes = split.Sizes.ToArray();
            sizes[index] = Math.Clamp(sizes[index] + delta, 0.12, 0.88);
            sizes[index + 1] = Math.Clamp(sizes[index + 1] - delta, 0.12, 0.88);
            var total = sizes.Sum();
            return split with { Sizes = sizes.Select(size => size / total).ToArray() };
        }
        return split with { Children = split.Children.Select(child => ResizeSplit(child, splitId, index, delta)).ToArray() };
    }

    private static IEnumerable<DockLeaf> Leaves(DockNode node) => node switch
    {
        DockLeaf leaf => [leaf],
        DockSplit split => split.Children.SelectMany(Leaves),
        _ => [],
    };
}
