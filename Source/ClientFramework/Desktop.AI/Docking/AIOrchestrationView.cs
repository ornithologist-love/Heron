using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Graphs;
using Heron.ClientControls.Tabs;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class AIOrchestrationView : DockPanel, IDisposable
{
    private enum ViewMode { Overview, Graph, Stages, Tree }
    private sealed record Detail(string? Assignment, string? Output, string? Provider, string? Model);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AIRuntime _runtime;
    private readonly AIView _conversation;
    private readonly AIFleetOverview _overview;
    private readonly NodeGraphCanvas _graph = new() { InitialMinimumZoom = .64, PreserveViewportOnUpdate = true };
    private readonly AIOrchestrationStages _stages = new();
    private readonly ListBox _list = new() { Classes = { "workspaceFileTree" } };
    private readonly TextBlock _state = GitHistoryLayout.Label("", "FgMetaBrush", 12);
    private readonly Grid _body = new() { RowDefinitions = new RowDefinitions("*,0,0") };
    private readonly GridSplitter _splitter = GitHistoryLayout.Splitter(false);
    private readonly DockPanel _detail = new();
    private readonly TextBlock _detailTitle = Label("", 12.5, true);
    private readonly TextBox _text = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        FontSize = 12.5, BorderThickness = new Thickness(0), Padding = new Thickness(12, 8),
        VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top,
    };
    private readonly Button _overviewMode = DockChrome.SegmentButton(Tr("tasks.overview"), Icon.Layer),
        _graphMode = DockChrome.SegmentButton("节点图", Icon.Flowchart),
        _stageMode = DockChrome.SegmentButton("阶段", Icon.TextBulletList),
        _treeMode = DockChrome.SegmentButton("树形列表", Icon.List);
    private readonly Button _active = DockChrome.FilterChip(Tr("tasks.active")), _issues = DockChrome.FilterChip(Tr("tasks.issues"));
    private readonly Button _agents = DockChrome.FilterChip(Tr("tasks.agent")), _fleet = DockChrome.FilterChip("Fleet");
    private readonly Button _open = WorkspaceHeaderTab.Tool(Icon.Chat, Tr("tasks.open"), 13);
    private readonly TextBox _search = new() { PlaceholderText = Tr("tasks.search"), MinWidth = 0, MinHeight = 26, FontSize = 12, Padding = new Thickness(8, 3) };
    private readonly Button _fit = WorkspaceHeaderTab.Tool(Icon.ArrowFit, "适应编排图");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly List<AIOrchestrationCard> _cards = [];
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private AIOrchestrationNode[] _nodes = [], _graphNodes = [];
    private AIFleetOverview.Lane[] _lanes = [];
    private JsonNode? _lastLanes;
    private bool _initialOverview = true;
    private AIOrchestrationProjection.Row[] _rows = [];
    private AIOrchestrationFilter _filter;
    private AIOrchestrationSource _source;
    private int _matchCount;
    private string? _sessionID, _selectedID;
    private CancellationTokenSource? _refresh, _detailRequest;
    private ViewMode _mode;
    private bool _disposed, _syncing, _hasSnapshot, _refreshFailed, _stagesDirty = true, _resetStageScroll;

    public AIOrchestrationView(AIRuntime runtime, AIView conversation, string? initialSession)
    {
        _runtime = runtime;
        _conversation = conversation;
        _overview = new(Select, target => _ = OpenSessionAsync(target));
        _sessionID = initialSession ?? conversation.DockSessionID;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _detail.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _text.Bind(TextBox.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _text.Bind(TextBox.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
        var graphStyles = new Uri("avares://Heron.ClientControls/Themes/AutomationGraph.axaml");
        Styles.Add(new StyleInclude(graphStyles) { Source = graphStyles });

        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, Tr("tasks.refresh"));
        _fit.Click += (_, _) => _graph.Fit();
        refresh.Click += async (_, _) => { await RefreshAsync(); await LoadDetailAsync(); };
        _overviewMode.Click += (_, _) => SetMode(ViewMode.Overview);
        _graphMode.Click += (_, _) => SetMode(ViewMode.Graph);
        _stageMode.Click += (_, _) => SetMode(ViewMode.Stages);
        _treeMode.Click += (_, _) => SetMode(ViewMode.Tree);
        var modes = DockChrome.SegmentSwitch(_overviewMode, _stageMode, _graphMode, _treeMode);
        modes.HorizontalAlignment = HorizontalAlignment.Left;
        var rightTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _fit, refresh },
        };
        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        headerRow.Children.Add(modes);
        Grid.SetColumn(rightTools, 2);
        headerRow.Children.Add(rightTools);
        var header = DockChrome.Toolbar(headerRow, new Thickness(8, 4, 6, 4));
        SetDock(header, Dock.Top);
        Children.Add(header);
        _search.Classes.Add("compact");
        AutomationProperties.SetName(_search, Tr("tasks.search"));
        _search.TextChanged += (_, _) => RenderProjection(resetView: true);
        _agents.Click += (_, _) => ToggleSource(AIOrchestrationSource.Subagent);
        _fleet.Click += (_, _) => ToggleSource(AIOrchestrationSource.Fleet);
        _active.Click += (_, _) => ToggleFilter(AIOrchestrationFilter.Active);
        _issues.Click += (_, _) => ToggleFilter(AIOrchestrationFilter.Issues);
        var filters = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(8, 6, 8, 4),
        };
        filters.Children.Add(_search);
        Grid.SetColumn(_agents, 1);
        Grid.SetColumn(_fleet, 2);
        Grid.SetColumn(_active, 3);
        Grid.SetColumn(_issues, 4);
        filters.Children.Add(_agents);
        filters.Children.Add(_fleet);
        filters.Children.Add(_active);
        filters.Children.Add(_issues);
        SetDock(filters, Dock.Top);
        Children.Add(filters);
        _state.Margin = new Thickness(10, 2, 10, 6);
        _state.TextWrapping = TextWrapping.Wrap;
        SetDock(_state, Dock.Top);
        Children.Add(_state);
        Children.Add(_body);
        _body.Children.Add(new Grid { Children = { _overview, _graph, _stages, _list } });
        Grid.SetRow(_splitter, 1);
        Grid.SetRow(_detail, 2);
        _body.Children.Add(_splitter);
        _body.Children.Add(_detail);
        _detail.IsVisible = _splitter.IsVisible = false;

        var close = WorkspaceHeaderTab.Tool(Icon.Dismiss, Tr("tasks.close"), 12);
        close.Click += (_, _) => Select(null);
        _open.IsVisible = false;
        _open.Click += async (_, _) =>
        {
            if (SelectedNode?.SessionID is { } target) await OpenSessionAsync(target);
        };
        var detailHeaderRow = new DockPanel { Children = { close, _open, _detailTitle } };
        SetDock(_open, Dock.Right);
        SetDock(close, Dock.Right);
        var detailHeader = DockChrome.Toolbar(detailHeaderRow, new Thickness(10, 4, 6, 4));
        SetDock(detailHeader, Dock.Top);
        _detail.Children.Add(detailHeader);
        _detail.Children.Add(_text);
        AutomationProperties.SetName(_text, Tr("tasks.details"));
        ScrollViewer.SetVerticalScrollBarVisibility(_text, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_graph, Tr("tasks.graph"));
        AutomationProperties.SetName(_list, Tr("tasks.tree"));
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemTemplate = TreeTemplate(ToggleBranch);
        _graph.SelectionChanged += i => { if (!_syncing) Select(i >= 0 && i < _graphNodes.Length ? _graphNodes[i].ID : null); };
        _list.SelectionChanged += (_, _) => { if (!_syncing) Select((_list.SelectedItem as AIOrchestrationProjection.Row)?.Node.ID); };

        SetMode(ViewMode.Overview);
        conversation.DockSessionChanged += ChangeSession;
        _timer.Tick += async (_, _) => { if (CanPoll) await RefreshAsync(); else StopPolling(); };
        AttachedToVisualTree += (_, _) => UpdatePolling();
        DetachedFromVisualTree += (_, _) => StopPolling();
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdatePolling(); };
        LayoutUpdated += (_, _) => { if (CanPoll != _timer.IsEnabled) UpdatePolling(); };
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, () =>
        {
            if (_disposed) return;
            // Recreate visual templates from the current snapshot without restarting polling or requesting details.
            RenderProjection(resetView: false, rebuild: true);
            if (SelectedNode is { } node) SetDetailHeading(node);
        }, typeof(AIOrchestrationProjection), typeof(AIOrchestrationNode), typeof(AIOrchestrationCard),
            typeof(AIOrchestrationStages), typeof(AIFleetOverview));
#endif
    }

    private async Task OpenSessionAsync(string target)
    {
        try { await _conversation.OpenSessionAsync(target); }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException or TimeoutException)
        {
            if (SelectedNode?.SessionID == target) _text.Text = Tr("tasks.openFailed");
            else _state.Text = Tr("tasks.openFailed");
        }
    }

    private bool Global => _mode == ViewMode.Overview;
    private bool CanPoll => !_disposed && (Global || _sessionID != null) && IsEffectivelyVisible && this.IsAttachedToVisualTree();
    private void UpdatePolling()
    {
        if (!CanPoll) { StopPolling(); return; }
        if (_timer.IsEnabled) return;
        _timer.Start();
        _ = RefreshAsync();
        _ = LoadDetailAsync();
    }

    private void StopPolling()
    {
        _timer.Stop();
        _refresh?.Cancel();
        _refresh = null;
        _detailRequest?.Cancel();
        _detailRequest = null;
    }

    private void ChangeSession(string? id)
    {
        if (id == _sessionID) return;
        _sessionID = id;
        if (!Global) ResetScope();
    }

    private void ResetScope()
    {
        StopPolling();
        _hasSnapshot = _refreshFailed = false;
        _lastLanes = null;
        _lanes = [];
        _collapsed.Clear();
        Select(null);
        _nodes = [];
        RenderProjection(resetView: true);
        UpdatePolling();
    }

    private async Task RefreshAsync()
    {
        if (!CanPoll || _refresh != null) return;
        using var request = _refresh = new CancellationTokenSource();
        try
        {
            var response = Global ? await _runtime.DockFleetOverviewAsync(request.Token)
                : await _runtime.DockOrchestrationAsync(_sessionID!, token: request.Token);
            request.Token.ThrowIfCancellationRequested();
            var old = SelectedNode;
            if (Global)
            {
                var data = response["lanes"] ?? throw new JsonException();
                if (!JsonNode.DeepEquals(_lastLanes, data))
                {
                    _lanes = data.Deserialize<AIFleetOverview.Lane[]>(Json) ?? [];
                    _lastLanes = data;
                    if (_initialOverview && _lanes.Length == 0 && _sessionID != null)
                    {
                        SetMode(ViewMode.Graph);
                        return;
                    }
                    RenderProjection(resetView: false);
                }
            }
            else
            {
                var nodes = response["nodes"]?.Deserialize<AIOrchestrationNode[]>(Json) ?? [];
                if (!_nodes.SequenceEqual(nodes))
                {
                    _stagesDirty |= !SameTopology(_nodes, nodes);
                    _nodes = nodes;
                    RenderProjection(resetView: false);
                }
            }
            _initialOverview = false;
            _hasSnapshot = true;
            _refreshFailed = false;
            if (SelectedNode is { } updated && updated != old)
            {
                SetDetailHeading(updated);
                if (updated.Status != old?.Status && !updated.IsBusy) CancelDetail();
                _ = LoadDetailAsync();
            }
            SyncState();
            if (SelectedNode?.IsBusy == true) _ = LoadDetailAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException)
        { if (!request.IsCancellationRequested) { _refreshFailed = true; SyncState(); } }
        finally { if (_refresh == request) _refresh = null; }
    }

    private bool HasFilter => _source != AIOrchestrationSource.All || _filter != AIOrchestrationFilter.All || !string.IsNullOrWhiteSpace(_search.Text);
    private AIOrchestrationNode? SelectedNode => _nodes.FirstOrDefault(n => n.ID == _selectedID);

    private void ToggleSource(AIOrchestrationSource source)
    {
        _source = _source == source ? AIOrchestrationSource.All : source;
        DockChrome.SetFilterSelected(_agents, _source == AIOrchestrationSource.Subagent, Tr("tasks.agent"));
        DockChrome.SetFilterSelected(_fleet, _source == AIOrchestrationSource.Fleet, "Fleet");
        RenderProjection(resetView: true);
    }

    private void ToggleFilter(AIOrchestrationFilter filter)
    {
        _filter = _filter == filter ? AIOrchestrationFilter.All : filter;
        DockChrome.SetFilterSelected(_active, _filter == AIOrchestrationFilter.Active, Tr("tasks.active"));
        DockChrome.SetFilterSelected(_issues, _filter == AIOrchestrationFilter.Issues, Tr("tasks.issues"));
        RenderProjection(resetView: true);
    }

    private void RenderProjection(bool resetView, bool rebuild = false)
    {
        if (Global)
        {
            _nodes = _overview.Render(_lanes, _search.Text, _filter, _source, resetView);
            if (SelectedNode == null) Select(null);
            SyncState();
            return;
        }
        var projection = AIOrchestrationProjection.Filter(_nodes, _search.Text, _filter, _collapsed, _source);
        // A phase reflects all its workers, including those hidden by the current filter.
        var members = _nodes.Where(n => n.Kind == "agent").ToLookup(n => n.ParentID, StringComparer.Ordinal);
        var nodes = projection.Graph.Select(node => node.Kind == "phase"
            ? node with { Status = AIOrchestrationStages.PhaseStatus(members[node.ID]) } : node).ToArray();
        var geometryChanged = rebuild || !SameTopology(_graphNodes, nodes);
        if (_selectedID != null && !nodes.Any(node => node.ID == _selectedID)) Select(null);
        _graphNodes = nodes;
        _stagesDirty |= geometryChanged;
        _resetStageScroll |= geometryChanged && resetView;
        _matchCount = projection.MatchCount;
        _syncing = true;
        try
        {
            if (rebuild) _list.ItemTemplate = TreeTemplate(ToggleBranch);
            if (geometryChanged)
            {
                _cards.Clear();
                var indices = nodes.Select((node, i) => (node.ID, i)).ToDictionary(x => x.ID, x => x.i, StringComparer.Ordinal);
                var edges = new List<GraphEdge>();
                for (var i = 0; i < nodes.Length; i++)
                {
                    var node = nodes[i];
                    if (node.ParentID is { } parent && indices.TryGetValue(parent, out var from)) edges.Add(new(from, i));
                    _cards.Add(new AIOrchestrationCard(node.ID, Select));
                }
                _graph.SetGraph(_cards.Select(card => (Control)card.Frame).ToArray(), edges, new Size(236, 52));
                if (resetView) _graph.ResetView();
            }
            for (var i = 0; i < nodes.Length; i++) _cards[i].Update(nodes[i], KindLabel(nodes[i]));
            if (_mode == ViewMode.Stages) SyncStages();
            if (!_rows.SequenceEqual(projection.Tree))
            {
                _rows = projection.Tree;
                _list.ItemsSource = _rows;
            }
            SyncSelection();
        }
        finally { _syncing = false; }
        SyncState();
    }

    private static bool SameTopology(AIOrchestrationNode[] before, AIOrchestrationNode[] after) =>
        before.Length == after.Length && !after.Where((node, i) =>
            node.ID != before[i].ID || node.ParentID != before[i].ParentID || node.Kind != before[i].Kind).Any();

    private void SyncStages()
    {
        if (_stagesDirty)
        {
            _stages.Rebuild(_nodes, _graphNodes, Select, _resetStageScroll);
            _stagesDirty = _resetStageScroll = false;
        }
        foreach (var node in _graphNodes) _stages.Update(node);
    }

    internal static FuncDataTemplate TreeTemplate(Action<string> toggleBranch) =>
        new(value => value is AIOrchestrationProjection.Row,
            (value, _) => value is AIOrchestrationProjection.Row row ? CreateTreeRow(row, toggleBranch) : null);

    private void ToggleBranch(string id)
    {
        if (!_collapsed.Remove(id)) _collapsed.Add(id);
        RenderProjection(resetView: false);
        // Replacing rows removes the old button. Keep keyboard focus in the list.
        _list.Focus();
    }

    private static Grid CreateTreeRow(AIOrchestrationProjection.Row row, Action<string> toggleBranch)
    {
        var grid = new Grid
        {
            Margin = new Thickness(2 + Math.Min(row.Depth, 7) * 11, 1, 4, 1), ColumnDefinitions = new ColumnDefinitions("26,*,Auto"),
        };
        if (row.HasChildren)
        {
            var toggle = WorkspaceHeaderTab.Tool(row.IsCollapsed ? Icon.ChevronRight : Icon.ChevronDown,
                $"{(row.IsCollapsed ? "展开" : "折叠")} {row.Node.Title}", 12);
            toggle.Click += (_, _) => toggleBranch(row.Node.ID);
            grid.Children.Add(toggle);
        }
        var label = Label(row.Node.Title, 12, row.Node.Kind != "agent");
        Grid.SetColumn(label, 1);
        var status = GitHistoryLayout.Label(Subtitle(row.Node), StatusBrush(row.Node), 11);
        Grid.SetColumn(status, 2);
        grid.Children.Add(label);
        grid.Children.Add(status);
        return grid;
    }

    private void Select(string? id)
    {
        if (_selectedID == id) return;
        CancelDetail();
        _selectedID = id;
        _syncing = true;
        try { SyncSelection(); } finally { _syncing = false; }
        var node = SelectedNode;
        _body.RowDefinitions[1].Height = new GridLength(node == null ? 0 : 6);
        if (node == null) _body.RowDefinitions[2].Height = new GridLength(0);
        else if (_body.RowDefinitions[2].Height.Value == 0) _body.RowDefinitions[2].Height = new GridLength(.55, GridUnitType.Star);
        _detail.IsVisible = _splitter.IsVisible = node != null;
        _text.Text = "";
        if (node != null) { SetDetailHeading(node); _text.Text = Tr("tasks.opening"); _ = LoadDetailAsync(); }
    }

    private void SyncSelection()
    {
        if (Global) { _overview.Select(_selectedID); return; }
        _graph.SelectNode(Array.FindIndex(_graphNodes, node => node.ID == _selectedID));
        _list.SelectedIndex = Array.FindIndex(_rows, row => row.Node.ID == _selectedID);
        if (_mode == ViewMode.Stages) _stages.Select(_selectedID);
    }

    private void CancelDetail() { _detailRequest?.Cancel(); _detailRequest = null; }

    private void SetDetailHeading(AIOrchestrationNode node)
    {
        _detailTitle.Text = $"{node.Title} · {Subtitle(node)}";
        _open.IsVisible = node.SessionID != null;
    }

    private async Task LoadDetailAsync()
    {
        if (!CanPoll || _detailRequest != null || SelectedNode is not { } selected ||
            (selected.OwnerID ?? _sessionID) is not { } session) return;
        using var request = _detailRequest = new CancellationTokenSource();
        try
        {
            var response = await _runtime.DockOrchestrationAsync(session, selected.DetailID ?? selected.ID, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var detail = response.Deserialize<Detail>(Json);
            var sections = new List<string>();
            if (detail?.Model is { Length: > 0 } model) sections.Add($"模型：{detail.Provider} · {model}");
            var fleet = SelectedNode?.IsFleet == true;
            if (detail?.Assignment is { Length: > 0 } assignment) sections.Add(Tr(fleet ? "tasks.message" : "tasks.work") + "\n" + assignment);
            if (detail?.Output is { Length: > 0 } output) sections.Add(Tr(fleet ? "tasks.reply" : "tasks.output") + "\n" + output);
            var text = sections.Count == 0 ? Tr("tasks.emptyDetail") : string.Join("\n\n", sections);
            if (_text.Text != text) _text.Text = text;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException)
        { if (!request.IsCancellationRequested) _text.Text = Tr("tasks.detailError"); }
        finally { if (_detailRequest == request) _detailRequest = null; }
    }

    private void SetMode(ViewMode mode)
    {
        var global = Global;
        if (_mode != mode) _initialOverview = false;
        _mode = mode;
        _overviewMode.Classes.Set("selected", Global);
        _search.PlaceholderText = Tr(Global ? "tasks.overviewSearch" : "tasks.search");
        AutomationProperties.SetName(_search, _search.PlaceholderText);
        _graphMode.Classes.Set("selected", mode == ViewMode.Graph);
        _stageMode.Classes.Set("selected", mode == ViewMode.Stages);
        _treeMode.Classes.Set("selected", mode == ViewMode.Tree);
        if (Global != global) ResetScope();
        if (mode == ViewMode.Stages) SyncStages();
        if (mode == ViewMode.Stages) _stages.Select(_selectedID);
        SyncState();
    }

    private void SyncState()
    {
        var agents = _nodes.Count(n => n.Kind == "agent");
        var messages = _nodes.Count(n => n.Kind == "fleet");
        var count = agents + messages;
        var running = _nodes.Count(n => n.Kind is "agent" or "fleet" && n.IsBusy);
        _state.Text = !Global && _sessionID == null ? Tr("tasks.select") : _refreshFailed ?
            Tr(_hasSnapshot ? "tasks.stale" : "tasks.error") : !_hasSnapshot ? Tr("tasks.loading") :
            Global ? _overview.State :
            count == 0 ? Tr("tasks.empty") : HasFilter ? (_matchCount == 0 ? Tr("tasks.noMatch") : Tr("tasks.matches", _matchCount)) :
            Tr("tasks.count", agents, messages, running);
        var hasResults = count > 0 && _graphNodes.Length > 1;
        _overview.IsVisible = Global && _lanes.Length > 0;
        _graph.IsVisible = hasResults && _mode == ViewMode.Graph;
        _stages.IsVisible = hasResults && _mode == ViewMode.Stages;
        _list.IsVisible = hasResults && _mode == ViewMode.Tree;
        _fit.IsVisible = _mode == ViewMode.Graph;
        _fit.IsEnabled = _graph.IsVisible;
        _search.IsEnabled = _agents.IsEnabled = _fleet.IsEnabled = _active.IsEnabled = _issues.IsEnabled = _hasSnapshot;
    }

    internal static string KindLabel(AIOrchestrationNode node) =>
        node.IsFleet ? Tr(node.Operation switch
        {
            "FleetReceive" => "tasks.receive", "FleetLookup" => "tasks.lookup", _ => "tasks.send"
        }) : node.Kind switch { "main" => Tr("tasks.current"), "run" => node.Operation switch
        {
            "Spawn" => "派发", "Fanout" => "并行", "GroupChat" => "多轮协作", "Handoff" => "交接", "ContinueAgent" => "续接", _ => "编排",
        }, "phase" => "阶段", _ => Tr("tasks.agent") };

    private static string Subtitle(AIOrchestrationNode node)
    {
        var kind = KindLabel(node);
        var status = StatusLabel(node);
        return status == null ? kind : $"{kind} · {status}";
    }

    internal static string? StatusLabel(AIOrchestrationNode node) => node.Status switch
    {
        "queued" => Tr("tasks.queued"), "busy" => Tr("tasks.busy"),
        "running" or "approved" => Tr("tasks.active"), "waiting" => Tr("tasks.waiting"),
        "completed" => Tr("tasks.completed"), "failed" => Tr("tasks.failed"),
        "interrupted" or "cancelled" => Tr("tasks.interrupted"), "rejected" or "denied" => Tr("tasks.rejected"), _ => null,
    };

    internal static string StatusBrush(AIOrchestrationNode node) => node.Status switch
    {
        "completed" => "SuccessFgBrush", "running" or "approved" => "InfoFgBrush", "failed" or "rejected" or "denied" => "DangerFgBrush",
        "waiting" or "queued" or "busy" or "interrupted" or "cancelled" => "WarningFgBrush", _ => "FgSecondaryBrush",
    };

    private static TextBlock Label(string text, double size, bool bold = false) =>
        GitHistoryLayout.Label(text, bold ? "FgPrimaryBrush" : "FgSecondaryBrush", size, bold);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _conversation.DockSessionChanged -= ChangeSession;
        StopPolling();
    }
}
