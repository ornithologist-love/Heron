using System.Text.Json;
using Heron.ClientControls.Tabs;
using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class DockConversationTabsTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#H6 Multi-Window and Lifecycle")]
    public void ReopeningSelectsTheSameTabAndClosingFallsBackWithoutClosingTools()
    {
        var tree = new DockTree();
        tree.OpenTab(DockConversationTabs.Empty);
        tree.OpenTab("tool");
        var chats = new DockConversationTabs(tree);
        chats.Open("alpha", preserveActive: true);
        var first = chats.Current;
        Assert.Equal("tool", tree.FindLeafWithTab(first)!.Active);
        chats.Open("beta");
        var second = chats.Current;
        chats.Open("alpha");
        Assert.Equal(new[] { first, "tool", second }, tree.FindLeafWithTab(first)!.Tabs);
        Assert.Equal(first, tree.FindLeafWithTab(first)!.Active);
        chats.Close(first);
        Assert.Equal(second, chats.Current);
        Assert.Equal(second, tree.FindLeafWithTab(second)!.Active);
        chats.Close(second);
        Assert.Empty(chats.OpenIDs);
        Assert.Equal("tool", tree.FindLeafWithTab("tool")!.Active);
        chats.Open("beta");
        Assert.Equal(second, Assert.Single(chats.OpenIDs));
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#H6 Multi-Window and Lifecycle")]
    public void RestoredSessionStaysInItsOwnPaneWhenOpenedFromAnotherPane()
    {
        var tree = new DockTree();
        var chats = new DockConversationTabs(tree);
        chats.Open("alpha");
        var first = chats.Current;
        var left = tree.FindLeafWithTab(first)!.Id;
        chats.Open("beta");
        var second = chats.Current;
        tree.MoveTab(second, left, DockDropZone.Right);
        var right = tree.FindLeafWithTab(second)!.Id;
        var restored = new DockTree { Root = JsonSerializer.Deserialize<DockNode>(JsonSerializer.Serialize(tree.Root))! };
        var tabs = new DockConversationTabs(restored);
        tabs.Restore(second);
        Assert.Equal(second, tabs.Current);
        tabs.Open("alpha", right);
        Assert.Equal(first, tabs.Current);
        Assert.Equal(left, restored.FindLeafWithTab(first)!.Id);
        Assert.Equal(second, restored.FindLeaf(right)!.Active);
        tabs.Close(first);
        Assert.Equal(second, tabs.Current);
    }
}
