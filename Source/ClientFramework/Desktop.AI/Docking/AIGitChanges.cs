using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Files;

namespace Heron.ClientFramework.AI;

internal sealed partial class AIGitView
{
    private sealed record GitFile(string Path, string Status, string? Group = null, bool Staged = false,
        string? OriginalPath = null, bool IsSubmodule = false);

    private async Task LoadChangesAsync()
    {
        if (_disposed || _sessionID is not { } sessionId || _repository is not { } repo) return;
        _statusRead?.Cancel();
        using var read = new CancellationTokenSource();
        _statusRead = read;
        _changes.Child ??= Message(Tr("git.loading"));
        try
        {
            var data = await _runtime.DockGitAsync("git.status", new { sessionId, repoRoot = repo.Path }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            _branch.Text = data["detached"]?.GetValue<bool>() == true ? "HEAD" : Text(data["branch"]);
            ToolTip.SetTip(_branch, _branch.Text);
            var conflicts = new List<GitFile>();
            var staged = new List<GitFile>();
            var changes = new List<GitFile>();
            foreach (var entry in Items(data["entries"]))
            {
                var xy = Text(entry["xy"]);
                var path = Text(entry["path"]);
                if (xy.Length != 2 || path.Length == 0) continue;
                var module = entry["isSubmodule"]?.GetValue<bool>() == true;
                if (xy is "DD" or "AA" || xy.Contains('U'))
                {
                    conflicts.Add(new(path, "U", Tr("git.conflicts"), IsSubmodule: module));
                    continue;
                }
                if (xy[0] is not (' ' or '?'))
                    staged.Add(new(path, xy[..1], Tr("git.staged"), true, entry["originalPath"]?.GetValue<string>(), module));
                if (xy[1] != ' ')
                    changes.Add(new(path, xy[1..], Tr("git.unstaged"), IsSubmodule: module));
            }
            if (conflicts.Count + staged.Count + changes.Count == 0)
            {
                _changes.Child = Message(data["isRepo"]?.GetValue<bool>() == true ? Tr("git.clean") : Tr("git.noRepo"));
                return;
            }
            var tree = CreateFileTree(conflicts.Concat(staged).Concat(changes), file => OpenDiffAsync(file));
            if (data["truncated"]?.GetValue<bool>() == true)
            {
                var limit = DockChrome.StatusBar(GitHistoryLayout.Label(Tr("git.truncated"), "WarningFgBrush", 12));
                SetDock(limit, Dock.Bottom);
                _changes.Child = new DockPanel { Children = { limit, tree } };
            }
            else _changes.Child = tree;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        { if (!read.IsCancellationRequested) _changes.Child = Message(error.Message); }
        finally { if (ReferenceEquals(_statusRead, read)) _statusRead = null; }
    }

    private static TextBlock Message(string text)
    {
        var label = GitHistoryLayout.Label(text, "FgSecondaryBrush", 13);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Top;
        label.Margin = new Thickness(10, 18);
        label.TextWrapping = TextWrapping.Wrap;
        return label;
    }

    // The same path may occur in both the index and working tree. Keep group
    // identity in the tree only, never in a Git pathspec or workspace read.
    private static WorkspaceFileTree CreateFileTree(IEnumerable<GitFile> files, Func<GitFile, Task> open)
    {
        var folders = new Dictionary<string, IReadOnlyList<WorkspaceFileEntry>>(StringComparer.Ordinal);
        var leaves = new Dictionary<string, GitFile>(StringComparer.Ordinal);
        var roots = new List<WorkspaceFileEntry>();
        foreach (var group in files.GroupBy(file => file.Group))
        {
            if (group.Key is not { } key) roots.AddRange(Build("", "", group));
            else
            {
                roots.Add(new(key, $"{key} ({group.Count()})", true));
                folders[key] = Build(key + "/", "", group);
            }
        }
        var tree = new WorkspaceFileTree
        {
            ListChildren = (entry, _) => Task.FromResult(folders[entry.FullPath]),
            OpenFile = entry => open(leaves[entry.FullPath]),
        };
        tree.SetRoots(roots, folders.Keys);
        return tree;

        IReadOnlyList<WorkspaceFileEntry> Build(string group, string prefix, IEnumerable<GitFile> items)
        {
            var nodes = new List<WorkspaceFileEntry>();
            foreach (var part in items.GroupBy(item => item.Path[prefix.Length..].Split('/', 2)[0], StringComparer.Ordinal))
            {
                var path = prefix + part.Key;
                var key = group + path;
                foreach (var file in part.Where(file => file.Path == path))
                {
                    nodes.Add(new(key, part.Key, false, file.Status));
                    leaves[key] = file;
                }
                var children = part.Where(file => file.Path.Length > path.Length).ToArray();
                if (children.Length == 0) continue;
                nodes.Add(new(key, part.Key, true));
                folders[key] = Build(group, path + "/", children);
            }
            return nodes.OrderByDescending(node => node.IsDirectory).ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
}
