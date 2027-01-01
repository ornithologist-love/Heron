using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using Heron.ClientControls.Text;

namespace Heron.ClientFramework.AI;

internal sealed partial class AIGitView
{
    private sealed record Commit(string Hash, string Subject, string Author, string Date, string Message, string[] Parents, string[] Refs);
    private sealed record Row(Commit Value, GitGraphRow Graph) { public override string ToString() => Value.Subject; }
    private readonly ListBox _list = new() { Classes = { "workspaceFileTree" }, ClipToBounds = true };
    private readonly TextBox _search = new() { PlaceholderText = Tr("git.search"), MinWidth = 0, MinHeight = 28, FontSize = 12, Padding = new Thickness(8, 4) };
    private readonly ComboBox _branches = new() { Classes = { "workspaceDropDown" }, MaxWidth = 175, MinHeight = 28, FontSize = 12 };
    private readonly Border _details = new();
    private readonly TextBlock _state = GitHistoryLayout.Label("", "FgSecondaryBrush", 13);
    private readonly Button _more = DockChrome.ActionButton(Tr("git.more"));
    private readonly List<Commit> _commits = [];
    private Row[] _rows = [];
    private string? _cursor;
    private CancellationTokenSource? _read, _selection;
    private bool _updatingBranches, _loaded;

    private GitHistoryPanel CreateHistory()
    {
        _details.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _more.IsVisible = false;
        _more.HorizontalAlignment = HorizontalAlignment.Center;
        _more.Margin = new Thickness(0, 6);
        var column = new DockPanel();
        var panel = new GitHistoryPanel(column, GitHistoryLayout.Splitter(true), _details);
        panel.SizeChanged += (_, _) => ApplyHistoryLayout();
        var toolbarGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        toolbarGrid.Children.Add(_search);
        Grid.SetColumn(_branches, 1);
        toolbarGrid.Children.Add(_branches);
        var toolbar = DockChrome.Toolbar(toolbarGrid, new Thickness(8, 5));
        toolbar.MinHeight = 39;
        SetDock(toolbar, Dock.Top);
        SetDock(_more, Dock.Bottom);
        column.Children.Add(toolbar);
        column.Children.Add(_more);
        column.Children.Add(new Grid { Children = { _list, _state } });
        _state.HorizontalAlignment = HorizontalAlignment.Center;
        _state.VerticalAlignment = VerticalAlignment.Top;
        _state.Margin = new Thickness(8, 18);
        _state.TextWrapping = TextWrapping.Wrap;
        _state.IsHitTestVisible = false;
        AutomationProperties.SetName(_list, Tr("git.commits"));
        AutomationProperties.SetName(_branches, Tr("git.branchFilter"));
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.ItemTemplate = HistoryTemplate();
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, () =>
        {
            if (_disposed) return;
            _list.ItemTemplate = HistoryTemplate();
            ApplyHistoryLayout();
        }, typeof(DockChrome));
#endif
        _list.SelectionChanged += async (_, _) => await LoadDetailsAsync();
        _search.TextChanged += (_, _) => RenderRows();
        _branches.SelectionChanged += async (_, _) => { if (!_updatingBranches) await LoadAsync(); };
        _more.Click += async (_, _) => await LoadAsync(append: true);
        return panel;
    }

    private void ApplyHistoryLayout() =>
        _history.ShowDetails(_list.SelectedItem != null, stacked: _history.Bounds.Width < GitHistoryPanel.WideWidth);

    private FuncDataTemplate HistoryTemplate() => new(x => x is Row, (x, _) => x is Row row ? Render(row) : null);

    private Control Render(Row row)
    {
        var c = row.Value;
        return GitHistoryLayout.CommitRow(row.Graph, c.Refs.Contains("HEAD"), c.Refs.Where(x => x != "HEAD").Select(x =>
            new GitHistoryRef(x, x.StartsWith("tag: ", StringComparison.Ordinal) ? GitHistoryRefKind.Other :
            x.Contains('/') ? GitHistoryRefKind.Remote : GitHistoryRefKind.Local)), c.Subject, c.Author, DateText(c.Date),
            $"{c.Hash}\n{c.Subject}\n{c.Author} · {DateText(c.Date)}");
    }

    private static string DateText(string date) => DateTimeOffset.TryParse(date, out var parsed) ? parsed.ToLocalTime().ToString("g") : date;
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
            _state.Text = Tr("git.loadingHistory");
        }
        _more.IsVisible = false;
        try
        {
            if (_sessionID is not { } id || _repository is not { } repo) return;
            var data = await _runtime.DockGitAsync("git.graph", new { sessionId = id, repoRoot = repo.Path, count = 150, branch, cursor = _cursor }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            _loaded = true;
            if (data["isRepo"]?.GetValue<bool>() != true)
            { _state.Text = Tr("git.noRepo"); return; }
            if (!append)
            {
                _updatingBranches = true;
                var options = new[] { new Branch(null, Tr("git.allBranches")) }.Concat(Items(data["branches"])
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
        { if (!read.IsCancellationRequested) _state.Text = error.Message == "graph-stale" ? Tr("git.stale") : error.Message; }
        finally { if (ReferenceEquals(_read, read)) _read = null; }
    }

    private void RenderRows(string? selected = null)
    {
        if (!_loaded) return;
        selected ??= (_list.SelectedItem as Row)?.Value.Hash;
        var query = _search.Text?.Trim();
        var rows = string.IsNullOrEmpty(query) ? _rows : _rows.Where(row => row.Value.Hash.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            row.Value.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Value.Author.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        // A filtered subset does not preserve adjacent graph edges.
        if (rows.Length != _rows.Length) rows = rows.Select(row => row with { Graph = new(0, row.Graph.Color, [], 1) }).ToArray();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(row => row.Value.Hash == selected) ?? rows.FirstOrDefault();
        _state.Text = rows.Length == 0 ? Tr("git.noCommits") : "";
    }

    private async Task LoadDetailsAsync()
    {
        _selection?.Cancel();
        if (_disposed) return;
        ApplyHistoryLayout();
        if (_list.SelectedItem is not Row row || _sessionID is not { } id || _repository is not { } repo)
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
        var files = new Border();
        var copy = WorkspaceHeaderTab.Tool(Icon.Copy, Tr("git.copy"));
        copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(commit.Hash); };
        var patch = WorkspaceHeaderTab.Tool(Icon.Document, Tr("git.patch"));
        patch.Click += async (_, _) => await ShowPatchAsync(commit, null);
        var count = GitHistoryLayout.Label(Tr("git.loadingFiles"), "FgPrimaryBrush", 12, true);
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
            var data = await _runtime.DockGitAsync("git.commit-files", new { sessionId = id, repoRoot = repo.Path, hash = commit.Hash }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            var entries = Items(data["entries"]).Select(n => new GitFile(Text(n["path"]), Text(n["status"])))
                .Where(item => item.Path.Length != 0).ToArray();
            count.Text = Tr("git.files", entries.Length);
            files.Child = CreateFileTree(entries, file => OpenDiffAsync(file, commit));
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        { if (!read.IsCancellationRequested) count.Text = error.Message; }
        finally { if (ReferenceEquals(_selection, read)) _selection = null; }
    }
}
