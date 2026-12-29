using Heron.ClientControls.Tabs;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class DockTreeTests
{
    private const string ConversationTab = "conversation";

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
