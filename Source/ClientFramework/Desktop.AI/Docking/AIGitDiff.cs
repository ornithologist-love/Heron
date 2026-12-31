using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Heron.ClientControls.Text;

namespace Heron.ClientFramework.AI;

internal sealed partial class AIGitView
{
    private async Task OpenDiffAsync(GitFile file, Commit? commit = null)
    {
        if (_disposed || _sessionID is not { } sessionId || _repository is not { } repo) return;
        var factory = _diffFactory();
        if (file.IsSubmodule || file.Status == "U" || factory == null && file.Status != "?")
        {
            await ShowPatchAsync(commit, file);
            return;
        }
        var path = repo.FilePath(file.Path);
        var version = commit?.Hash ?? (file.Staged ? "index" : "worktree");
        var tabId = $"git-diff:{sessionId}:{repo.Path}:{version}:{file.Path}";
        if (commit != null && _activateTab(tabId)) return;

        _preview?.Cancel();
        using var read = new CancellationTokenSource();
        _preview = read;
        var token = read.Token;
        var parent = commit != null ? commit.Parents.FirstOrDefault() : file.Staged ? "HEAD" : ":0";
        var oldTitle = parent switch { null => Tr("git.empty"), ":0" => Tr("git.index"), "HEAD" => "HEAD", _ => parent[..8] };
        var newTitle = commit != null ? commit.Hash[..8] : file.Staged ? Tr("git.index") : Tr("git.worktree");
        var title = $"{Path.GetFileName(path)} · {newTitle}";

        async Task<string?> Revision(string rev, string relativePath)
        {
            var result = await _runtime.DockGitAsync("git.show", new { sessionId, repoRoot = repo.Path, rev, path = relativePath }, token);
            return result["content"]?.GetValue<string>();
        }

        async Task<string?> WorkingFile()
        {
            var result = await _runtime.DockFileAsync("fs.read", new { sessionId, path }, token);
            return Text(result["kind"]) switch
            {
                "text" => Text(result["content"]),
                "binary" => null,
                _ => throw new InvalidOperationException(Tr("git.large")),
            };
        }

        try
        {
            var before = parent == null || file.Status is "A" or "?" ? Task.FromResult<string?>("") :
                Revision(parent, file.OriginalPath ?? file.Path);
            var after = file.Status == "D" ? Task.FromResult<string?>("") :
                commit != null ? Revision(commit.Hash, file.Path) : file.Staged ? Revision(":0", file.Path) : WorkingFile();
            await Task.WhenAll(before, after);
            token.ThrowIfCancellationRequested();
            // A gitlink is not a blob. The patch carries its old and new object IDs.
            if (before.Result == null || after.Result == null && (commit != null || file.Staged))
            {
                await ShowPatchAsync(commit, file);
                return;
            }
            Control view = after.Result == null || before.Result.Contains('\0') || after.Result.Contains('\0')
                ? Message(Tr("git.binary"))
                : factory == null ? new TextCanvas { Text = after.Result, SyntaxFileName = path, ShowLineNumbers = true }
                : factory(new(path, oldTitle, newTitle, before.Result, after.Result));
            _openDiffTab(tabId, title, path, view);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        { if (!token.IsCancellationRequested) _openDiffTab(tabId, title, path, Message(error.Message)); }
        finally { if (ReferenceEquals(_preview, read)) _preview = null; }
    }

    private async Task ShowPatchAsync(Commit? commit, GitFile? file)
    {
        if (_disposed || _sessionID is not { } sessionId || _repository is not { } repo) return;
        _preview?.Cancel();
        using var read = new CancellationTokenSource();
        _preview = read;
        var title = file?.Path ?? commit!.Subject;
        try
        {
            var result = await _runtime.DockGitAsync(commit == null ? "git.diff" : "git.commit-diff",
                new { sessionId, repoRoot = repo.Path, hash = commit?.Hash, path = file?.Path, staged = file?.Staged == true }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var patch = Text(result["diff"]);
            var window = new Window
            {
                Title = title, Width = 880, Height = 570,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextCanvas { Text = string.IsNullOrEmpty(patch) ? Tr("git.noPatch") : patch, SyntaxFileName = "commit.diff", ShowLineNumbers = true },
            };
            window.Bind(Window.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
            window.Show(owner);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        {
            if (read.IsCancellationRequested) return;
            if (commit == null) _changes.Child = Message(error.Message);
            else _state.Text = error.Message;
        }
        finally { if (ReferenceEquals(_preview, read)) _preview = null; }
    }
}
