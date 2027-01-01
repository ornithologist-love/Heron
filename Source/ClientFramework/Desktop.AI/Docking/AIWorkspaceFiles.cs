using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class AIWorkspaceFiles : DockPanel, IDisposable
{
    private sealed record Scope(string SessionID, string Root, bool CanWrite);
    private readonly AIRuntime _runtime;
    private readonly AIView _conversation;
    private readonly WorkspaceFileTree _tree;
    private readonly Func<AIDockOpenRequest, Task> _open;
    private readonly Func<Task> _showConversation;
    private string? _sessionID;
    private Scope? _scope;
    private CancellationTokenSource? _loading;
    private bool _disposed;
#if DEBUG
    private int _activeCommands;
    internal bool CanReloadForDevelopment => _activeCommands == 0;
#endif

    public AIWorkspaceFiles(AIRuntime runtime, AIView conversation, string? sessionID,
        Func<AIDockOpenRequest, Task> open, Func<Task> showConversation)
    {
        _runtime = runtime;
        _conversation = conversation;
        _open = open;
        _showConversation = showConversation;
        _sessionID = conversation.DockSessionID ?? sessionID;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _tree = new WorkspaceFileTree { ListChildren = ChildrenAsync, OpenFile = OpenFileAsync, MenuItems = MenuFor };
        Children.Add(CreateToolbar());
        Children.Add(_tree);
        conversation.DockSessionChanged += OnSessionChanged;
        AttachedToVisualTree += (_, _) => { if (_scope == null) _ = RefreshScopeAsync(); };
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, () => Children[0] = CreateToolbar(), typeof(DockChrome));
#endif
    }

    private Control CreateToolbar()
    {
        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, "刷新");
        var collapse = WorkspaceHeaderTab.Tool(Icon.ArrowCollapseAll, "折叠全部");
        refresh.Click += async (_, _) => await RefreshScopeAsync();
        collapse.Click += async (_, _) => await _tree.CollapseAllAsync();
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { refresh, collapse },
        };
        var heading = GitHistoryLayout.Label("项目", "FgPrimaryBrush", 12.5, true);
        var row = new DockPanel { Children = { tools, heading } };
        SetDock(tools, Dock.Right);
        var toolbar = DockChrome.Toolbar(row, new Thickness(10, 4, 6, 4));
        SetDock(toolbar, Dock.Top);
        return toolbar;
    }

    private void OnSessionChanged(string? id)
    {
        if (_sessionID == id) return;
        _sessionID = id;
        _scope = null;
        _tree.SetRoots([]);
        _ = RefreshScopeAsync();
    }

    private async Task RefreshScopeAsync()
    {
        if (_disposed) return;
        _loading?.Cancel();
        using var loading = new CancellationTokenSource();
        _loading = loading;
        try
        {
            if (_sessionID is not { Length: > 0 } sessionID)
            {
                _tree.SetStatus("请选择一个工作区会话。");
                return;
            }
            var result = await _runtime.DockFileAsync("session.cwd", new { sessionId = sessionID }, loading.Token);
            loading.Token.ThrowIfCancellationRequested();
            if (result["cwd"]?.GetValue<string>() is not { Length: > 0 } path) return;
            _scope = new Scope(sessionID, path, result["canWrite"]?.GetValue<bool>() == true);
            var name = result["root"]?.GetValue<string>();
            _tree.SetRoots([new(path, string.IsNullOrEmpty(name) ? path : name, true)]);
            await _tree.RefreshAsync();
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException)
        {
            _scope = null;
            _tree.SetRoots([]);
            _tree.SetStatus(error.Message);
        }
        finally { if (ReferenceEquals(_loading, loading)) _loading = null; }
    }

    private async Task<IReadOnlyList<WorkspaceFileEntry>> ChildrenAsync(WorkspaceFileEntry directory, CancellationToken token)
    {
        var scope = _scope ?? throw new InvalidOperationException("请选择一个工作区会话。");
        var data = await _runtime.DockFileAsync("fs.tree", new
        {
            sessionId = scope.SessionID, cwd = scope.Root, path = directory.FullPath, exclude = new[] { ".git" },
        }, token);
        return data["entries"]!.AsArray().Where(item => item != null).Select(item => new WorkspaceFileEntry(
            item!["path"]!.GetValue<string>(), item["name"]!.GetValue<string>(), item["isDir"]!.GetValue<bool>())).ToArray();
    }

    private Task OpenFileAsync(WorkspaceFileEntry row) => _scope is { } scope
        ? _open(new("editor", row.Name, row.FullPath, null, null, scope.SessionID, null)) : Task.CompletedTask;

    private IEnumerable<Control> MenuFor(WorkspaceFileRow row)
    {
        if (_scope is not { } scope) yield break;
        var entry = row.Entry;
        var root = row.Level == 0;
        yield return Item(entry.IsDirectory ? (row.Expanded ? "折叠" : "展开") : "打开文件", () => _tree.ToggleAsync(row));
        yield return Item("@ 到对话", async () =>
        {
            if (!IsCurrent(scope)) return;
            await _showConversation();
            if (!IsCurrent(scope)) return;
            var inserted = await _conversation.RequestPresentationAsync("dock-file-reference", new { sessionId = scope.SessionID, path = entry.FullPath, isDir = entry.IsDirectory });
            if (inserted.ValueKind != System.Text.Json.JsonValueKind.True) _tree.SetStatus("未能引用该路径。");
        });
        yield return new Separator();
        if (entry.IsDirectory && scope.CanWrite)
        {
            yield return Item("新建文件夹", () => EditAsync(scope, entry, "fs.mkdir", "新建文件夹"));
            yield return Item("新建文件", () => EditAsync(scope, entry, "fs.createFile", "新建文件"));
        }
        yield return Item("复制相对地址", () => CopyAsync(Path.GetRelativePath(scope.Root, entry.FullPath).Replace('\\', '/')));
        yield return Item("复制绝对地址", () => CopyAsync(entry.FullPath));
        if (!root && scope.CanWrite)
        {
            yield return new Separator();
            yield return Item("重命名", () => EditAsync(scope, entry, "fs.rename", "重命名"));
            yield return Item("删除", () => EditAsync(scope, entry, "fs.remove", "删除"));
        }
    }

    private MenuItem Item(string title, Func<Task> action)
    {
        var item = new MenuItem { Header = title };
        item.Click += async (_, _) =>
        {
#if DEBUG
            _activeCommands++;
#endif
            try { await action(); }
            catch (Exception error) when (error is IOException or InvalidOperationException or HttpRequestException or UnauthorizedAccessException)
            { _tree.SetStatus(error.Message); }
#if DEBUG
            finally { _activeCommands--; }
#endif
        };
        return item;
    }

    private Task CopyAsync(string path) => TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(path) ?? Task.CompletedTask;

    private bool IsCurrent(Scope scope) => !_disposed && ReferenceEquals(_scope, scope);

    private async Task EditAsync(Scope scope, WorkspaceFileEntry entry, string action, string title)
    {
        if (!IsCurrent(scope) || !scope.CanWrite || TopLevel.GetTopLevel(this) is not Window owner) return;
        var deleting = action == "fs.remove";
        var input = new TextBox { Text = action == "fs.rename" ? entry.Name : "", PlaceholderText = "名称" };
        var content = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        if (deleting)
        {
            var prompt = new TextBlock
            {
                Text = $"永久删除「{entry.Name}」？目录中的内容也会被删除。",
                TextWrapping = TextWrapping.Wrap,
            };
            prompt.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
            content.Children.Add(prompt);
        }
        else content.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var accept = DockChrome.ActionButton(title, role: deleting ? "buttonDanger" : "buttonPrimary");
        accept.IsDefault = !deleting;
        var cancel = DockChrome.ActionButton("取消", role: "buttonSecondary");
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        content.Children.Add(buttons);
        var dialog = DockChrome.Dialog(title, content, 365);
        if (!deleting) dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        else dialog.Opened += (_, _) => cancel.Focus();
        cancel.Click += (_, _) => dialog.Close(false);
        accept.Click += (_, _) => { if (deleting || !string.IsNullOrWhiteSpace(input.Text)) dialog.Close(true); };
        if (!await dialog.ShowDialog<bool>(owner) || !IsCurrent(scope)) return;
        await _runtime.DockFileAsync(action, new { sessionId = scope.SessionID, cwd = scope.Root,
            path = entry.FullPath, name = input.Text, confirmed = deleting });
        if (IsCurrent(scope)) await _tree.RefreshAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        _conversation.DockSessionChanged -= OnSessionChanged;
        _loading?.Cancel();
    }
}
