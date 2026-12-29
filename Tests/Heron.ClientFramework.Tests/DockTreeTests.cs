using Heron.ClientControls.Tabs;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class DockTreeTests
{
    private const string ConversationTab = "conversation";
    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void ReorderKeepsTheActiveTab()
    {
        var tree = new DockTree();
        tree.OpenTab(ConversationTab);
        tree.OpenTab("editor");
        var pane = tree.FindLeafWithTab("editor")!;
        tree.Reorder(pane.Id, ConversationTab, 1);
        var reordered = tree.FindLeaf(pane.Id)!;
        Assert.Equal(ConversationTab, reordered.Tabs.Last());
        Assert.Equal(pane.Active, reordered.Active);
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void ConversationIsARegularTabThatCanShareAPaneAndTearOff()
    {
        var tree = new DockTree();
        tree.OpenTab(ConversationTab);
        Assert.Equal([ConversationTab], tree.FindLeafWithTab(ConversationTab)!.Tabs);

        tree.OpenTab("editor");
        var conversationPane = tree.FindLeafWithTab(ConversationTab)!;
        Assert.Contains("editor", conversationPane.Tabs);
        Assert.Equal(conversationPane.Id, tree.FindLeafWithTab("editor")!.Id);

        tree.MoveTab("editor", conversationPane.Id, DockDropZone.Right);
        Assert.Equal(conversationPane.Id, tree.FindLeafWithTab(ConversationTab)!.Id);
        Assert.NotEqual(conversationPane.Id, tree.FindLeafWithTab("editor")!.Id);

        var torn = tree.TearOff(ConversationTab, 40, 50);
        Assert.DoesNotContain(ConversationTab, tree.FindLeaf(conversationPane.Id)?.Tabs ?? []);
        Assert.NotNull(tree.FindFloatWithTab(ConversationTab));
        Assert.Equal(torn.Id, tree.FindFloatWithTab(ConversationTab)!.Id);
        Assert.NotNull(tree.FindLeafWithTab("editor"));
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void ClosedTabCanReopenInAnotherPane()
    {
        var tree = new DockTree();
        tree.OpenTab(ConversationTab);
        tree.OpenTab("git");
        tree.CloseTab(ConversationTab);
        Assert.Null(tree.FindLeafWithTab(ConversationTab));
        Assert.NotNull(tree.FindLeafWithTab("git"));

        tree.OpenTab(ConversationTab, tree.FindLeafWithTab("git")!.Id);
        Assert.Contains(ConversationTab, tree.FindLeafWithTab("git")!.Tabs);

    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void TabsCanSplitTearOffAndDockBack()
    {
        var tree = new DockTree();
        tree.OpenTab(ConversationTab);
        tree.OpenTab("editor");
        tree.OpenTab("git");
        var editorPane = tree.FindLeafWithTab("editor")!;
        tree.MoveTab("git", editorPane.Id, DockDropZone.Down);
        Assert.Equal(editorPane.Id, tree.FindLeafWithTab("editor")!.Id);
        Assert.NotEqual(editorPane.Id, tree.FindLeafWithTab("git")!.Id);

        var torn = tree.TearOff("git", 40, 50);
        Assert.DoesNotContain("git", tree.FindLeaf(editorPane.Id)?.Tabs ?? []);
        Assert.NotNull(tree.FindFloatWithTab("git"));
        Assert.Equal(torn.Id, tree.FindFloatWithTab("git")!.Id);

        tree.MoveTab("git", editorPane.Id, DockDropZone.Right);
        Assert.Null(tree.FindFloatWithTab("git"));
        Assert.NotNull(tree.FindLeafWithTab("git"));
        Assert.NotNull(tree.FindLeafWithTab(ConversationTab));
    }
}
