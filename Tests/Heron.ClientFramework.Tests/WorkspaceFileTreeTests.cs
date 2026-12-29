using Avalonia.Controls;
using Heron.ClientControls.Files;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class WorkspaceFileTreeTests
{
    [Fact]
    [Anchor("Docs/client-controls.md#workspace-file-tree")]
    public async Task ReplacingRootsCancelsOldEnumerationAndReadsOnlyExpandedDirectories()
    {
        HeadlessAppSupport.EnsureInitialized();
        var oldRoot = new WorkspaceFileEntry("old", "old", true);
        var currentRoot = new WorkspaceFileEntry("current", "current", true);
        var child = new WorkspaceFileEntry("current/child", "child", true);
        var oldResults = new TaskCompletionSource<IReadOnlyList<WorkspaceFileEntry>>();
        var reads = new List<WorkspaceFileEntry>();
        var tree = new WorkspaceFileTree
        {
            OpenFile = _ => Task.CompletedTask,
            ListChildren = (entry, _) =>
            {
                reads.Add(entry);
                return entry == oldRoot ? oldResults.Task : Task.FromResult<IReadOnlyList<WorkspaceFileEntry>>([child]);
            },
        };
        tree.SetRoots([oldRoot]);
        var oldRefresh = tree.RefreshAsync();
        tree.SetRoots([currentRoot]);
        await tree.RefreshAsync();
        oldResults.SetResult([new("old/late", "late", false)]);
        await oldRefresh;
        var list = Assert.IsType<ListBox>(tree.Content is DockPanel panel ? panel.Children.Last() : null);
        Assert.Null(list.ItemTemplate!.Build(null));
        Assert.Equal(new[] { oldRoot, currentRoot }, reads);
        Assert.Equal(new[] { currentRoot, child }, list.Items.Cast<WorkspaceFileRow>().Select(row => row.Entry));
    }
}
