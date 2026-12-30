using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using Heron.ClientControls.Text;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class AIGitHistory : DockPanel, IDisposable
{
    private sealed record Commit(string Hash, string Subject, string Author, string Date, string Message, string[] Parents, string[] Refs);
    private sealed record Row(Commit Value, GitGraphRow Graph) { public override string ToString() => Value.Subject; }
    private readonly AIProductRuntime _runtime;
    private readonly AIProductView _conversation;
    private readonly Func<Func<AICommitDiffInput, Control>?>? _diffFactory;
    private readonly Func<string, bool>? _activateTab;
    private readonly Action<string, string, string, Control>? _openDiffTab;
    private readonly AIFileActivityView _activity;
    private readonly WorkspaceHeaderTabStrip _strip = new();
    private readonly ListBox _list = new() { Classes = { "workspaceFileTree" }, ClipToBounds = true };
    private readonly TextBox _search = new() { PlaceholderText = "文本或哈希", MinWidth = 0, MinHeight = 28, FontSize = 12, Padding = new Thickness(8, 4) };
    private readonly ComboBox _branches = new() { Classes = { "workspaceDropDown" }, MaxWidth = 175, MinHeight = 28, FontSize = 12 };
    private readonly Border _details = new();
    private readonly TextBlock _state = GitHistoryLayout.Label("", "FgSecondaryBrush", 13);
    private readonly Button _more = DockChrome.ActionButton("加载更多");
    private readonly Grid _surface = new();
    private readonly DockPanel _historyColumn = new();
    private readonly WorkspaceHeaderTab _git = new("Git", Icon.History), _round = new("本轮文件", Icon.Document);
    private readonly GitHistoryPanel _history;
    private readonly List<Commit> _commits = [];
    private Row[] _rows = [];
    private string? _sessionID, _cursor;
    private CancellationTokenSource? _read, _selection;
    private bool _updatingBranches, _loaded, _disposed;
    private bool _isRepo;

    public AIGitHistory(AIProductRuntime runtime, AIProductView conversation, string? sessionID,
        Func<Func<AICommitDiffInput, Control>?>? diffFactory = null,
        Func<string, bool>? activateTab = null,
        Action<string, string, string, Control>? openDiffTab = null)
    {
        _runtime = runtime;
        _conversation = conversation;
        _diffFactory = diffFactory;
        _activateTab = activateTab;
        _openDiffTab = openDiffTab;
        _sessionID = conversation.DockSessionID ?? sessionID;
        _activity = new AIFileActivityView(runtime, _sessionID);
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _details.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _more.IsVisible = false;
        _more.HorizontalAlignment = HorizontalAlignment.Center;
        _more.Margin = new Thickness(0, 6);
        _strip.Add(_git);
        _strip.Add(_round);
        _strip.SelectedTab = _git;
        var subBar = DockChrome.SubTabBar(_strip);
        SetDock(subBar, Dock.Top);
        Children.Add(subBar);
        Children.Add(_surface);
        _history = new GitHistoryPanel(_historyColumn, GitHistoryLayout.Splitter(true), _details);
        _surface.Children.Add(_history);
        _surface.Children.Add(_activity);
        ApplyHistoryLayout();
        _history.SizeChanged += (_, _) => ApplyHistoryLayout();

        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, "刷新提交历史");
        refresh.Click += async (_, _) => await LoadAsync();
        var toolbarGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        toolbarGrid.Children.Add(_search);
        Grid.SetColumn(_branches, 1);
        Grid.SetColumn(refresh, 2);
        toolbarGrid.Children.Add(_branches);
        toolbarGrid.Children.Add(refresh);
        var toolbar = DockChrome.Toolbar(toolbarGrid, new Thickness(8, 5));
        toolbar.MinHeight = 39;
        SetDock(toolbar, Dock.Top);
        SetDock(_more, Dock.Bottom);
        _historyColumn.Children.Add(toolbar);
        _historyColumn.Children.Add(_more);
        _historyColumn.Children.Add(new Grid { Children = { _list, _state } });
        _state.HorizontalAlignment = HorizontalAlignment.Center;
        _state.VerticalAlignment = VerticalAlignment.Top;
        _state.Margin = new Thickness(8, 18);
        _state.TextWrapping = TextWrapping.Wrap;
        _state.IsHitTestVisible = false;
        AutomationProperties.SetName(_list, "提交历史");
        AutomationProperties.SetName(_branches, "历史分支");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.ItemTemplate = new FuncDataTemplate(x => x is Row, (x, _) => x is Row row ? Render(row) : null);
        _list.SelectionChanged += async (_, _) => await LoadDetailsAsync();
        _search.TextChanged += (_, _) => RenderRows();
        _branches.SelectionChanged += async (_, _) => { if (!_updatingBranches) await LoadAsync(); };
        _more.Click += async (_, _) => await LoadAsync(append: true);
        _strip.SelectionChanged += _ => ShowLens();
        conversation.DockSessionChanged += OnSessionChanged;
        AttachedToVisualTree += (_, _) => { if (!_loaded && _read == null) _ = LoadAsync(); };
    }

    private void ApplyHistoryLayout()
    {
        _search.IsVisible = _branches.IsVisible = _isRepo;
        _history.ShowDetails(_isRepo, stacked: _history.Bounds.Width < GitHistoryPanel.WideWidth);
    }

    private void OnSessionChanged(string? sessionID)
    {
        if (_sessionID == sessionID) return;
        _sessionID = sessionID;
        _activity.SetSession(sessionID);
        _selection?.Cancel();
        _updatingBranches = true;
        _branches.ItemsSource = null;
        _isRepo = false;
        ApplyHistoryLayout();
        _search.Text = null;
        _updatingBranches = false;
        _ = LoadAsync();
    }

    private void ShowLens()
    {
        var round = ReferenceEquals(_strip.SelectedTab, _round);
        _history.IsVisible = !round;
        _activity.IsVisible = round;
    }

    private Control Render(Row row)
    {
        var c = row.Value;
        return GitHistoryLayout.CommitRow(row.Graph, c.Refs.Contains("HEAD"), c.Refs.Where(x => x != "HEAD").Select(x =>
            new GitHistoryRef(x, x.StartsWith("tag: ", StringComparison.Ordinal) ? GitHistoryRefKind.Other :
            x.Contains('/') ? GitHistoryRefKind.Remote : GitHistoryRefKind.Local)), c.Subject, c.Author, DateText(c.Date),
            $"{c.Hash}\n{c.Subject}\n{c.Author} · {DateText(c.Date)}");
    }

    private static string DateText(string date) => DateTimeOffset.TryParse(date, out var parsed) ? parsed.ToLocalTime().ToString("g") : date;
    private static IEnumerable<JsonNode> Items(JsonNode? value) => value is JsonArray array ? array.OfType<JsonNode>() : [];
    private static string Text(JsonNode? value) => value?.GetValue<string>() ?? "";
    private sealed record Branch(string? Ref, string Name) { public override string ToString() => Name; }

    private async Task LoadAsync(bool append = false)
    {
        if (_disposed || append && _cursor == null) return;
        _read?.Cancel();
        using var read = new CancellationTokenSource();
        _read = read;
        var branch = (_branches.SelectedItem as Branch)?.Ref;
        var prior = (_list.SelectedItem as Row)?.Value.Hash;
        if (!append)
        {
            // Keep the current split and search focus while reloading the same repository.
            _selection?.Cancel();
            _cursor = null;
            _commits.Clear();
            _rows = [];
            _list.ItemsSource = null;
            _details.Child = null;
            _state.Text = "正在读取提交…";
        }
        _more.IsVisible = false;
        try
        {
            if (_sessionID is not { Length: > 0 } id)
            { _state.Text = "请选择一个工作区会话。"; return; }
            var data = await _runtime.DockGitAsync("git.graph", new { sessionId = id, count = 150, branch, cursor = _cursor }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            _loaded = true;
            _isRepo = data["isRepo"]?.GetValue<bool>() == true;
            ApplyHistoryLayout();
            if (!_isRepo)
            { _state.Text = "当前工作区不是 Git 仓库。"; return; }
            if (!append)
            {
                _updatingBranches = true;
                var options = new[] { new Branch(null, "所有分支") }.Concat(Items(data["branches"])
                    .Select(node => new Branch(Text(node["ref"]), Text(node["name"])))).ToArray();
                _branches.ItemsSource = options;
                _branches.SelectedItem = options.FirstOrDefault(option => option.Ref == branch) ?? options[0];
                _updatingBranches = false;
            }
            _commits.AddRange(Items(data["entries"]).Select(node => new Commit(Text(node["hashFull"]), Text(node["subject"]),
                Text(node["author"]), Text(node["date"]), Text(node["message"]), Items(node["parents"]).Select(Text).ToArray(), Items(node["refs"]).Select(Text).ToArray())));
            _cursor = data["nextCursor"]?.GetValue<string>();
            var graph = GitHistoryGraph.Layout(_commits.Select(commit => new GitHistoryNode(commit.Hash, commit.Parents)));
            _rows = _commits.Select((commit, index) => new Row(commit, graph[index])).ToArray();
            _more.IsVisible = _cursor != null;
            RenderRows(prior);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        { if (!read.IsCancellationRequested) _state.Text = error.Message == "graph-stale" ? "提交历史已变化，请刷新。" : error.Message; }
        finally { if (ReferenceEquals(_read, read)) _read = null; }
    }

    private void RenderRows(string? selected = null)
    {
        if (!_isRepo) return;
        selected ??= (_list.SelectedItem as Row)?.Value.Hash;
        var query = _search.Text?.Trim();
        var rows = string.IsNullOrEmpty(query) ? _rows : _rows.Where(row => row.Value.Hash.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            row.Value.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Value.Author.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        // A filtered subset does not preserve adjacent graph edges.
        if (rows.Length != _rows.Length) rows = rows.Select(row => row with { Graph = new(0, row.Graph.Color, [], 1) }).ToArray();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(row => row.Value.Hash == selected) ?? rows.FirstOrDefault();
        _state.Text = rows.Length == 0 ? "没有匹配的提交。" : "";
    }

    private async Task LoadDetailsAsync()
    {
        _selection?.Cancel();
        if (_disposed) return;
        if (_list.SelectedItem is not Row row || _sessionID is not { } id)
        {
            _details.Child = null;
            return;
        }
        using var read = new CancellationTokenSource();
        _selection = read;
        var commit = row.Value;
        var message = new SelectableTextBlock
        {
            Text = commit.Message.Trim(), TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold, FontSize = 13,
        };
        message.Bind(SelectableTextBlock.ForegroundProperty, new DynamicResourceExtension("FgPrimaryBrush"));
        var meta = new SelectableTextBlock
        {
            Text = $"{commit.Hash[..Math.Min(8, commit.Hash.Length)]} · {commit.Author} · {DateText(commit.Date)}",
            TextWrapping = TextWrapping.Wrap, FontSize = 12,
        };
        meta.Bind(SelectableTextBlock.ForegroundProperty, new DynamicResourceExtension("FgSecondaryBrush"));
        var info = new StackPanel { Spacing = 6, Margin = new Thickness(12, 10), Children = { message, meta } };
        if (commit.Refs.Length > 0)
        {
            var refs = new TextBlock { Text = string.Join(", ", commit.Refs), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            refs.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgLinkBrush"));
            info.Children.Add(refs);
        }
        if (commit.Parents.Length > 0)
        {
            var parents = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, Margin = new Thickness(0, 2, 0, 0) };
            foreach (var parent in commit.Parents)
            {
                var link = new Button
                {
                    Content = "↰ " + parent[..Math.Min(8, parent.Length)],
                    Classes = { "contentButton", "buttonQuiet", "buttonSmall" },
                    MinWidth = 0,
                    MinHeight = 24,
                    Padding = new Thickness(8, 2),
                    FontFamily = CodeFonts.Mono,
                    FontSize = 11.5,
                };
                link.Click += (_, _) =>
                {
                    if (_list.Items.OfType<Row>().FirstOrDefault(item => item.Value.Hash == parent) is { } target)
                    { _list.SelectedItem = target; _list.ScrollIntoView(target); }
                };
                parents.Children.Add(link);
            }
            info.Children.Add(parents);
        }
        var descendants = new Dictionary<string, IReadOnlyList<WorkspaceFileEntry>>(StringComparer.Ordinal);
        var files = new WorkspaceFileTree { ListChildren = (entry, _) => Task.FromResult(descendants.GetValueOrDefault(entry.FullPath, [])),
            OpenFile = file => OpenFileDiffAsync(id, commit, file) };
        var copy = WorkspaceHeaderTab.Tool(Icon.Copy, "复制完整提交哈希");
        copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(commit.Hash); };
        var patch = WorkspaceHeaderTab.Tool(Icon.Document, "查看补丁");
        patch.Click += async (_, _) => await ShowPatchAsync(id, commit, null);
        var count = GitHistoryLayout.Label("正在读取文件…", "FgPrimaryBrush", 12, true);
        var detailActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { patch, copy },
        };
        var toolsRow = new DockPanel { Children = { detailActions, count } };
        SetDock(detailActions, Dock.Right);
        var tools = DockChrome.Toolbar(toolsRow, new Thickness(10, 5, 6, 5));
        tools.MinHeight = 39;
        _details.Child = GitHistoryLayout.Details(tools, files, GitHistoryLayout.Splitter(false), new ScrollViewer { Content = info });
        try
        {
            var data = await _runtime.DockGitAsync("git.commit-files", new { sessionId = id, hash = commit.Hash }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            var entries = Items(data["entries"]).Select(n => (Path: Text(n["path"]), Status: Text(n["status"])))
                .Where(item => !string.IsNullOrEmpty(item.Path)).ToArray();
            count.Text = $"{entries.Length} 个文件";
            IReadOnlyList<WorkspaceFileEntry> Build(string prefix, IEnumerable<(string Path, string Status)> paths)
            {
                var nodes = new List<WorkspaceFileEntry>();
                foreach (var group in paths.GroupBy(item => item.Path[prefix.Length..].Split('/')[0], StringComparer.Ordinal))
                {
                    var full = prefix + group.Key;
                    var nestedPrefix = full + "/";
                    var nested = new List<(string Path, string Status)>();
                    foreach (var item in group)
                    {
                        if (item.Path.Length == full.Length) nodes.Add(new(full, group.Key, false, item.Status));
                        else if (item.Path.StartsWith(nestedPrefix, StringComparison.Ordinal)) nested.Add(item);
                    }
                    if (nested.Count > 0)
                    {
                        nodes.Add(new(full, group.Key, true));
                        descendants[full] = Build(nestedPrefix, nested);
                    }
                }
                return nodes.OrderByDescending(node => node.IsDirectory).ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            files.SetRoots(Build("", entries), expandDescendants: descendants.Keys);
            await files.RefreshAsync();
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        { if (!read.IsCancellationRequested) count.Text = error.Message; }
        finally { if (ReferenceEquals(_selection, read)) _selection = null; }
    }

    private async Task OpenFileDiffAsync(string id, Commit commit, WorkspaceFileEntry file)
    {
        if (_sessionID != id) return;
        var factory = _diffFactory?.Invoke();
        if (factory == null || _openDiffTab == null)
        {
            await ShowPatchAsync(id, commit, file.FullPath);
            return;
        }
        var tabId = $"git-diff:{id}:{commit.Hash}:{file.FullPath}";
        if (_activateTab?.Invoke(tabId) == true) return;

        var parent = commit.Parents.FirstOrDefault();
        var shortHash = commit.Hash[..Math.Min(8, commit.Hash.Length)];
        var oldTitle = parent == null ? "空" : parent[..Math.Min(8, parent.Length)];
        var title = $"{Path.GetFileName(file.FullPath)} · {shortHash}";
        try
        {
            var beforeTask = parent == null || string.Equals(file.Status, "A", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult("")
                : ReadRevisionTextAsync(id, parent, file.FullPath);
            var afterTask = string.Equals(file.Status, "D", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult("")
                : ReadRevisionTextAsync(id, commit.Hash, file.FullPath);
            await Task.WhenAll(beforeTask, afterTask);
            if (_disposed || _sessionID != id) return;
            var before = beforeTask.Result;
            var after = afterTask.Result;
            if (before.Contains('\0') || after.Contains('\0'))
            {
                var binary = new TextBlock
                {
                    Text = "二进制文件，无法显示文本差异。",
                    Margin = new Thickness(16, 14),
                    TextWrapping = TextWrapping.Wrap,
                };
                binary.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgSecondaryBrush"));
                _openDiffTab(tabId, title, file.FullPath, binary);
                return;
            }
            var view = factory(new AICommitDiffInput(file.FullPath, oldTitle, shortHash, before, after));
            _openDiffTab(tabId, title, file.FullPath, view);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        {
            _state.Text = error.Message;
        }
    }

    private async Task<string> ReadRevisionTextAsync(string sessionId, string rev, string path)
    {
        var result = await _runtime.DockGitAsync("git.show", new { sessionId, rev, path });
        return result["content"]?.GetValue<string>() ?? "";
    }

    private async Task ShowPatchAsync(string id, Commit commit, string? path)
    {
        if (_sessionID != id) return;
        try
        {
            var result = await _runtime.DockGitAsync("git.commit-diff", new { sessionId = id, hash = commit.Hash, path });
            if (_disposed || _sessionID != id || TopLevel.GetTopLevel(this) is not Window owner) return;
            var patch = Text(result["diff"]);
            var window = new Window
            {
                Title = path ?? commit.Subject, Width = 880, Height = 570,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextCanvas { Text = string.IsNullOrEmpty(patch) ? "此提交没有文本差异。" : patch, SyntaxFileName = "commit.diff", ShowLineNumbers = true },
            };
            window.Bind(Window.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
            window.Show(owner);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException) { _state.Text = error.Message; }
    }

    public void Dispose()
    {
        _disposed = true;
        _conversation.DockSessionChanged -= OnSessionChanged;
        _read?.Cancel();
        _selection?.Cancel();
        _activity.Dispose();
    }
}
