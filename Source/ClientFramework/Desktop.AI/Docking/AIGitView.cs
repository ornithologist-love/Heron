using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed partial class AIGitView : DockPanel, IDisposable
{
    private sealed record Repository(string Path, string Name)
    {
        public override string ToString() => Name;
        public string FilePath(string path) => Path == "." ? path : $"{Path}/{path}";
    }

    private readonly AIRuntime _runtime;
    private readonly AIView _conversation;
    private readonly Func<Func<AICommitDiffInput, Control>?> _diffFactory;
    private readonly Func<string, bool> _activateTab;
    private readonly Action<string, string, string, Control> _openDiffTab;
    private readonly AIFileActivityView _activity;
    private readonly WorkspaceHeaderTabStrip _strip = new();
    private readonly WorkspaceHeaderTab _changesTab = new(Tr("git.changes"), Icon.Branch);
    private readonly WorkspaceHeaderTab _historyTab = new(Tr("git.history"), Icon.History);
    private readonly WorkspaceHeaderTab _round = new(Tr("git.round"), Icon.Document);
    private readonly ComboBox _repositories = new()
    {
        Classes = { "workspaceDropDown" }, MinWidth = 0, MinHeight = 28, FontSize = 12,
        HorizontalAlignment = HorizontalAlignment.Stretch, IsVisible = false,
    };
    private readonly TextBlock _branch = GitHistoryLayout.Label("", "FgSecondaryBrush", 12);
    private readonly Border _repositoryBar;
    private readonly Border _changes = new();
    private readonly TextBlock _notice = GitHistoryLayout.Label("", "FgSecondaryBrush", 13);
    private readonly GitHistoryPanel _history;
    private string? _selectedSessionID, _sessionID, _workspace;
    private Repository? _repository;
    private CancellationTokenSource? _discovery, _statusRead, _preview;
    private bool _updatingRepositories, _disposed;

    public AIGitView(AIRuntime runtime, AIView conversation, string? sessionID,
        Func<Func<AICommitDiffInput, Control>?> diffFactory, Func<string, bool> activateTab,
        Action<string, string, string, Control> openDiffTab)
    {
        _runtime = runtime;
        _conversation = conversation;
        _diffFactory = diffFactory;
        _activateTab = activateTab;
        _openDiffTab = openDiffTab;
        _selectedSessionID = conversation.DockSessionID ?? sessionID;
        _activity = new AIFileActivityView(runtime, _selectedSessionID);
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _strip.Add(_changesTab);
        _strip.Add(_historyTab);
        _strip.Add(_round);
        _strip.SelectedTab = _changesTab;
        var subBar = DockChrome.SubTabBar(_strip);
        SetDock(subBar, Dock.Top);
        Children.Add(subBar);

        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, Tr("git.refresh"));
        refresh.Click += async (_, _) => await RefreshAsync(force: true);
        _branch.MaxWidth = 145;
        _branch.Margin = new Thickness(8, 0);
        AutomationProperties.SetName(_repositories, Tr("git.repository"));
        ToolTip.SetTip(_repositories, Tr("git.repository"));
        var bar = new DockPanel { Children = { refresh, _branch, _repositories } };
        SetDock(refresh, Dock.Right);
        SetDock(_branch, Dock.Right);
        _repositoryBar = DockChrome.Toolbar(bar);
        SetDock(_repositoryBar, Dock.Top);
        Children.Add(_repositoryBar);

        _notice.Margin = new Thickness(10, 18);
        _notice.HorizontalAlignment = HorizontalAlignment.Center;
        _notice.VerticalAlignment = VerticalAlignment.Top;
        _notice.TextWrapping = TextWrapping.Wrap;
        _history = CreateHistory();
        Children.Add(new Grid { Children = { _changes, _history, _notice, _activity } });
        _strip.SelectionChanged += _ => ShowLens();
        _repositories.SelectionChanged += (_, _) =>
        {
            if (!_updatingRepositories && _repositories.SelectedItem is Repository repo) SelectRepository(repo);
        };
        conversation.DockSessionChanged += OnSessionChanged;
        AttachedToVisualTree += (_, _) => { if (_workspace == null && _discovery == null) _ = RefreshAsync(); };
        ShowLens();
    }

    private void OnSessionChanged(string? sessionID)
    {
        if (_selectedSessionID == sessionID) return;
        _selectedSessionID = sessionID;
        _activity.SetSession(sessionID);
        _ = RefreshAsync();
    }

    private async Task RefreshAsync(bool force = false)
    {
        if (_disposed) return;
        _discovery?.Cancel();
        if (_selectedSessionID is not { Length: > 0 } sessionId)
        {
            _sessionID = _workspace = null;
            SelectRepository(null);
            _notice.Text = Tr("git.selectSession");
            return;
        }
        using var read = new CancellationTokenSource();
        _discovery = read;
        if (_workspace == null) _notice.Text = Tr("git.loading");
        try
        {
            // Keep the displayed repository bound to its original session until the new root is known.
            var scope = await _runtime.DockFileAsync("session.cwd", new { sessionId }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            if (scope["cwd"]?.GetValue<string>() is not { Length: > 0 } cwd)
                throw new InvalidOperationException(Tr("git.selectSession"));
            _sessionID = sessionId;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(_workspace, cwd, comparison))
            {
                _workspace = cwd;
                SelectRepository(null);
                _notice.Text = Tr("git.loading");
            }
            else if (!force && _repository != null) return;

            var data = await _runtime.DockGitAsync("git.repositories", new { sessionId, cwd }, read.Token);
            read.Token.ThrowIfCancellationRequested();
            var repos = Items(data["repositories"]).Select(item => new Repository(Text(item["path"]), Text(item["name"]))).ToArray();
            var selected = repos.FirstOrDefault(r => r.Path == _repository?.Path) ?? repos.FirstOrDefault();
            _updatingRepositories = true;
            _repositories.ItemsSource = repos;
            _repositories.SelectedItem = selected;
            _updatingRepositories = false;
            _notice.Text = selected == null ? Tr("git.noRepo") : "";
            SelectRepository(selected);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
        {
            if (read.IsCancellationRequested) return;
            _sessionID = _workspace = null;
            SelectRepository(null);
            _notice.Text = error.Message;
        }
        finally { if (ReferenceEquals(_discovery, read)) _discovery = null; }
    }

    private void SelectRepository(Repository? repository)
    {
        _statusRead?.Cancel();
        _preview?.Cancel();
        _read?.Cancel();
        _selection?.Cancel();
        _loaded = false;
        if (_repository != repository)
        {
            _updatingBranches = true;
            _branches.ItemsSource = null;
            _updatingBranches = false;
            _search.Text = null;
            _branch.Text = "";
            _changes.Child = null;
            _list.ItemsSource = null;
            _details.Child = null;
            _commits.Clear();
            _rows = [];
            _cursor = null;
        }
        _repository = repository;
        _repositories.IsVisible = repository != null;
        ShowLens();
    }

    private void ShowLens()
    {
        var round = ReferenceEquals(_strip.SelectedTab, _round);
        _activity.IsVisible = round;
        _repositoryBar.IsVisible = !round;
        _notice.IsVisible = !round && _repository == null;
        _changes.IsVisible = _repository != null && ReferenceEquals(_strip.SelectedTab, _changesTab);
        _branch.IsVisible = _changes.IsVisible;
        _history.IsVisible = _repository != null && ReferenceEquals(_strip.SelectedTab, _historyTab);
        if (_changes.IsVisible) _ = LoadChangesAsync();
        if (_history.IsVisible && !_loaded) _ = LoadAsync();
    }

    private static IEnumerable<JsonNode> Items(JsonNode? value) => value is JsonArray array ? array.OfType<JsonNode>() : [];
    private static string Text(JsonNode? value) => value?.GetValue<string>() ?? "";

    public void Dispose()
    {
        _disposed = true;
        _conversation.DockSessionChanged -= OnSessionChanged;
        _discovery?.Cancel();
        _statusRead?.Cancel();
        _preview?.Cancel();
        _read?.Cancel();
        _selection?.Cancel();
        _activity.Dispose();
    }
}
