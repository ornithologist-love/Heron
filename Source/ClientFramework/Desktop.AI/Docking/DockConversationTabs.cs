using Heron.ClientControls.Tabs;

namespace Heron.ClientFramework.AI;

/// <summary>Session identity is part of the persisted tab ID. The initial empty tab has no session yet.</summary>
internal sealed class DockConversationTabs(DockTree tree)
{
    internal const string Empty = "conversation";
    private const string Prefix = Empty + ":";
    public string Current { get; private set; } = Empty;
    public static string? Session(string? id) =>
        id != null && id.StartsWith(Prefix, StringComparison.Ordinal) && id.Length > Prefix.Length
            ? id[Prefix.Length..] : null;
    public static bool IsConversation(string? id) => id == Empty || Session(id) != null;
    public IEnumerable<string> OpenIDs => tree.AllLeaves().SelectMany(leaf => leaf.Tabs).Where(IsConversation);
    public static string Tab(string sessionID) => Prefix + sessionID;

    public void Open(string sessionID, string? pane = null, bool preserveActive = false)
    {
        var id = Tab(sessionID);
        var placeholder = tree.FindLeafWithTab(Empty);
        var target = pane ?? tree.FindLeafWithTab(Current)?.Id;
        var previous = placeholder?.Active;
        var position = placeholder?.Tabs.ToList().IndexOf(Empty) ?? -1;
        tree.OpenTab(id, target);
        if (placeholder != null)
        {
            tree.CloseTab(Empty);
            tree.Reorder(placeholder.Id, id, position);
            if (preserveActive && previous != null && previous != Empty) tree.Activate(placeholder.Id, previous);
        }
        Current = id;
    }

    public void Select(string? id)
    {
        if (IsConversation(id) && tree.FindLeafWithTab(id!) != null) Current = id!;
    }

    public void Restore(string? selected)
    {
        Current = OpenIDs.FirstOrDefault() ?? Empty;
        Select(tree.AllLeaves().Select(leaf => leaf.Active).FirstOrDefault(IsConversation));
        Select(selected);
    }

    public void Close(string id)
    {
        if (tree.FindLeafWithTab(id) is not { } pane) return;
        tree.CloseTab(id);
        var samePane = tree.FindLeaf(pane.Id);
        if (IsConversation(id) && pane.Active == id && samePane?.Tabs.LastOrDefault(IsConversation) is { } next)
            tree.Activate(pane.Id, next);
        if (id != Current) return;
        Restore(tree.FindLeaf(pane.Id)?.Active);
    }
}
