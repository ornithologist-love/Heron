using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Graphs;
using Heron.ClientControls.Tabs;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class AIOrchestrationView : DockPanel, IDisposable
{
    private enum ViewMode { Graph, Stages, Tree }
    private sealed record Detail(string? Assignment, string? Output, string? Provider, string? Model);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AIProductRuntime _runtime;
    private readonly AIProductView _conversation;
    private readonly NodeGraphCanvas _graph = new() { InitialMinimumZoom = .56, PreserveViewportOnUpdate = true };
    private readonly Border _graphHost = new();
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
    private readonly Button _graphMode = DockChrome.SegmentButton("节点图", Icon.Flowchart),
        _stageMode = DockChrome.SegmentButton("阶段", Icon.TextBulletList),
        _treeMode = DockChrome.SegmentButton("树形列表", Icon.List);
    private readonly Button _active = DockChrome.FilterChip("进行中"), _issues = DockChrome.FilterChip("异常");
    private readonly TextBox _search = new() { PlaceholderText = "搜索子任务", MinWidth = 0, MinHeight = 26, FontSize = 12, Padding = new Thickness(8, 3) };
    private readonly Button _fit = WorkspaceHeaderTab.Tool(Icon.ArrowFit, "适应编排图");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly List<(Button Button, FluentIcon Icon, TextBlock Title, TextBlock Status)> _cards = [];
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private AIOrchestrationNode[] _nodes = [], _graphNodes = [];
    private AIOrchestrationProjection.Row[] _rows = [];
    private AIOrchestrationFilter _filter;
    private int _matchCount;
    private string? _sessionID, _selectedID;
    private CancellationTokenSource? _refresh, _detailRequest;
    private ViewMode _mode;
    private bool _disposed, _syncing, _hasSnapshot, _refreshFailed, _stagesDirty = true, _resetStageScroll;

    public AIOrchestrationView(AIProductRuntime runtime, AIProductView conversation, string? initialSession)
    {
        _runtime = runtime;
        _conversation = conversation;
        _sessionID = initialSession ?? conversation.DockSessionID;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _graphHost.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgContentBrush"));
        _graphHost.Child = _graph;
        _detail.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _text.Bind(TextBox.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _text.Bind(TextBox.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
        var treeStyle = new Uri("avares://Heron.ClientControls/Themes/WorkspaceFileTree.axaml");
        Styles.Add(new StyleInclude(treeStyle) { Source = treeStyle });
        AddNodeCardStyles();

        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, "刷新子任务");
        _fit.Click += (_, _) => _graph.Fit();
        refresh.Click += async (_, _) => { await RefreshAsync(); await LoadDetailAsync(); };
        _graphMode.Click += (_, _) => SetMode(ViewMode.Graph);
        _stageMode.Click += (_, _) => SetMode(ViewMode.Stages);
        _treeMode.Click += (_, _) => SetMode(ViewMode.Tree);
        var modes = DockChrome.SegmentSwitch(_stageMode, _graphMode, _treeMode);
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
        AutomationProperties.SetName(_search, "搜索子任务");
        _search.TextChanged += (_, _) => RenderProjection(resetView: true);
        _active.Click += (_, _) => ToggleFilter(AIOrchestrationFilter.Active);
        _issues.Click += (_, _) => ToggleFilter(AIOrchestrationFilter.Issues);
        var filters = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(8, 6, 8, 4),
        };
        filters.Children.Add(_search);
        Grid.SetColumn(_active, 1);
        Grid.SetColumn(_issues, 2);
        filters.Children.Add(_active);
        filters.Children.Add(_issues);
        SetDock(filters, Dock.Top);
        Children.Add(filters);
        _state.Margin = new Thickness(10, 2, 10, 6);
        _state.TextWrapping = TextWrapping.Wrap;
        SetDock(_state, Dock.Top);
        Children.Add(_state);
        Children.Add(_body);
        _body.Children.Add(new Grid { Children = { _graphHost, _stages, _list } });
        Grid.SetRow(_splitter, 1);
        Grid.SetRow(_detail, 2);
        _body.Children.Add(_splitter);
        _body.Children.Add(_detail);
        _detail.IsVisible = _splitter.IsVisible = false;

        var close = WorkspaceHeaderTab.Tool(Icon.Dismiss, "关闭子任务详情", 12);
        close.Click += (_, _) => Select(null);
        var detailHeaderRow = new DockPanel { Children = { close, _detailTitle } };
        SetDock(close, Dock.Right);
        var detailHeader = DockChrome.Toolbar(detailHeaderRow, new Thickness(10, 4, 6, 4));
        SetDock(detailHeader, Dock.Top);
        _detail.Children.Add(detailHeader);
        _detail.Children.Add(_text);
        AutomationProperties.SetName(_text, "子任务输出详情");
        ScrollViewer.SetVerticalScrollBarVisibility(_text, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_graph, "子任务编排图");
        AutomationProperties.SetName(_list, "子任务树形列表");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemTemplate = TreeTemplate(ToggleBranch);
        _graph.SelectionChanged += i => { if (!_syncing) Select(i >= 0 && i < _graphNodes.Length ? _graphNodes[i].ID : null); };
        _list.SelectionChanged += (_, _) => { if (!_syncing) Select((_list.SelectedItem as AIOrchestrationProjection.Row)?.Node.ID); };

        SetMode(ViewMode.Graph);
        conversation.DockSessionChanged += ChangeSession;
        _timer.Tick += async (_, _) => { if (CanPoll) await RefreshAsync(); else StopPolling(); };
        AttachedToVisualTree += (_, _) => UpdatePolling();
        DetachedFromVisualTree += (_, _) => StopPolling();
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdatePolling(); };
        LayoutUpdated += (_, _) => { if (CanPoll != _timer.IsEnabled) UpdatePolling(); };
    }

    private bool CanPoll => !_disposed && _sessionID != null && IsEffectivelyVisible && this.IsAttachedToVisualTree();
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
        StopPolling();
        _sessionID = id;
        _hasSnapshot = _refreshFailed = false;
        _collapsed.Clear();
        Select(null);
        _nodes = [];
        RenderProjection(resetView: true);
        UpdatePolling();
    }

    private async Task RefreshAsync()
    {
        if (!CanPoll || _sessionID is not { } id || _refresh != null) return;
        using var request = _refresh = new CancellationTokenSource();
        try
        {
            var response = await _runtime.DockOrchestrationAsync(id, token: request.Token);
            request.Token.ThrowIfCancellationRequested();
            var nodes = response["nodes"]?.Deserialize<AIOrchestrationNode[]>(Json) ?? [];
            _hasSnapshot = true;
            _refreshFailed = false;
            if (!_nodes.SequenceEqual(nodes))
            {
                var old = SelectedNode;
                _stagesDirty |= !SameTopology(_nodes, nodes);
                _nodes = nodes;
                if (SelectedNode == null) Select(null);
                RenderProjection(resetView: false);
                if (SelectedNode is { } updated && updated != old)
                {
                    SetDetailHeading(updated);
                    if (updated.Status != old?.Status && !updated.IsBusy) CancelDetail();
                    _ = LoadDetailAsync();
                }
            }
            SyncState();
            if (SelectedNode?.IsBusy == true) _ = LoadDetailAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException)
        { if (!request.IsCancellationRequested) { _refreshFailed = true; SyncState(); } }
        finally { if (_refresh == request) _refresh = null; }
    }

    private bool HasFilter => _filter != AIOrchestrationFilter.All || !string.IsNullOrWhiteSpace(_search.Text);
    private AIOrchestrationNode? SelectedNode => _nodes.FirstOrDefault(n => n.ID == _selectedID);

    private void ToggleFilter(AIOrchestrationFilter filter)
    {
        _filter = _filter == filter ? AIOrchestrationFilter.All : filter;
        DockChrome.SetFilterSelected(_active, _filter == AIOrchestrationFilter.Active, "进行中");
        DockChrome.SetFilterSelected(_issues, _filter == AIOrchestrationFilter.Issues, "异常");
        RenderProjection(resetView: true);
    }

    private void RenderProjection(bool resetView)
    {
        var projection = AIOrchestrationProjection.Filter(_nodes, _search.Text, _filter, _collapsed);
        var nodes = projection.Graph;
        var geometryChanged = !SameTopology(_graphNodes, nodes);
        _graphNodes = nodes;
        _stagesDirty |= geometryChanged;
        _resetStageScroll |= geometryChanged && resetView;
        _matchCount = projection.MatchCount;
        _syncing = true;
        try
        {
            if (geometryChanged)
            {
                _cards.Clear();
                var indices = nodes.Select((node, i) => (node.ID, i)).ToDictionary(x => x.ID, x => x.i, StringComparer.Ordinal);
                var edges = new List<GraphEdge>();
                for (var i = 0; i < nodes.Length; i++)
                {
                    var node = nodes[i];
                    if (node.ParentID is { } parent && indices.TryGetValue(parent, out var from)) edges.Add(new(from, i));
                    _cards.Add(CreateCard(node));
                }
                _graph.SetGraph(_cards.Select(card => (Control)card.Button).ToArray(), edges, new Size(204, 58));
                if (resetView) _graph.ResetView();
            }
            for (var i = 0; i < nodes.Length; i++) UpdateCard(nodes[i], _cards[i]);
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
        var members = _nodes.Where(n => n.Kind == "agent").ToLookup(n => n.ParentID, StringComparer.Ordinal);
        foreach (var node in _graphNodes)
            _stages.Update(node.Kind == "phase" ? node with { Status = AIOrchestrationStages.PhaseStatus(members[node.ID]) } : node);
    }

    private (Button Button, FluentIcon Icon, TextBlock Title, TextBlock Status) CreateCard(AIOrchestrationNode node)
    {
        var icon = new FluentIcon { Icon = StatusIcon(node), IconSize = IconSize.Size16, VerticalAlignment = VerticalAlignment.Center };
        var title = Label(node.Title, 12.5, true);
        var summary = Label(Subtitle(node), 11);
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, summary } };
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Children = { icon, text },
        };
        Grid.SetColumn(text, 1);
        var button = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 6),
            Classes = { "orchestrationNode" },
            Content = layout,
        };
        button.Click += (_, _) => Select(node.ID);
        return (button, icon, title, summary);
    }

    private static void UpdateCard(AIOrchestrationNode node, (Button Button, FluentIcon Icon, TextBlock Title, TextBlock Status) card)
    {
        var subtitle = Subtitle(node);
        if (AutomationProperties.GetName(card.Button) == $"{node.Title} · {subtitle}") return;
        card.Icon.Icon = StatusIcon(node);
        card.Title.Text = node.Title;
        card.Status.Text = subtitle;
        var brush = StatusBrush(node);
        if (!Equals(card.Status.Tag, brush))
        {
            card.Status.Tag = brush;
            card.Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brush);
            card.Icon[!FluentIcon.ForegroundProperty] = new DynamicResourceExtension(brush);
        }
        AutomationProperties.SetName(card.Button, $"{node.Title} · {subtitle}");
        ToolTip.SetTip(card.Button, node.Title);
    }

    private void AddNodeCardStyles()
    {
        var card = new Style(s => s.OfType<Button>().Class("orchestrationNode"));
        card.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush")));
        card.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush")));
        card.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)));
        card.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)));
        card.Setters.Add(new Setter(CursorProperty, new Cursor(StandardCursorType.Hand)));
        Styles.Add(card);

        var hover = new Style(s => s.OfType<Button>().Class("orchestrationNode").Class(":pointerover").Template().OfType<ContentPresenter>());
        hover.Setters.Add(new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension("BgHoverBrush")));
        hover.Setters.Add(new Setter(ContentPresenter.BorderBrushProperty, new DynamicResourceExtension("BorderStrongBrush")));
        Styles.Add(hover);

        var pressed = new Style(s => s.OfType<Button>().Class("orchestrationNode").Class(":pressed").Template().OfType<ContentPresenter>());
        pressed.Setters.Add(new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension("BgPressedBrush")));
        pressed.Setters.Add(new Setter(ContentPresenter.BorderBrushProperty, new DynamicResourceExtension("BorderStrongBrush")));
        Styles.Add(pressed);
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
        if (node != null) { SetDetailHeading(node); _text.Text = "正在读取子任务详情…"; _ = LoadDetailAsync(); }
    }

    private void SyncSelection()
    {
        _graph.SelectNode(Array.FindIndex(_graphNodes, node => node.ID == _selectedID));
        _list.SelectedIndex = Array.FindIndex(_rows, row => row.Node.ID == _selectedID);
        if (_mode == ViewMode.Stages) _stages.Select(_selectedID);
    }

    private void CancelDetail() { _detailRequest?.Cancel(); _detailRequest = null; }

    private void SetDetailHeading(AIOrchestrationNode node) => _detailTitle.Text = $"{node.Title} · {Subtitle(node)}";

    private async Task LoadDetailAsync()
    {
        if (!CanPoll || _detailRequest != null || _sessionID is not { } session || _selectedID is not { } node) return;
        using var request = _detailRequest = new CancellationTokenSource();
        try
        {
            var response = await _runtime.DockOrchestrationAsync(session, node, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var detail = response.Deserialize<Detail>(Json);
            var sections = new List<string>();
            if (detail?.Model is { Length: > 0 } model) sections.Add($"模型：{detail.Provider} · {model}");
            if (detail?.Assignment is { Length: > 0 } assignment) sections.Add("任务\n" + assignment);
            if (detail?.Output is { Length: > 0 } output) sections.Add("输出\n" + output);
            var text = sections.Count == 0 ? "没有可预览的任务或输出。" : string.Join("\n\n", sections);
            if (_text.Text != text) _text.Text = text;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException)
        { if (!request.IsCancellationRequested) _text.Text = "无法读取子任务详情。"; }
        finally { if (_detailRequest == request) _detailRequest = null; }
    }

    private void SetMode(ViewMode mode)
    {
        _mode = mode;
        _graphMode.Classes.Set("selected", mode == ViewMode.Graph);
        _stageMode.Classes.Set("selected", mode == ViewMode.Stages);
        _treeMode.Classes.Set("selected", mode == ViewMode.Tree);
        if (mode == ViewMode.Stages) SyncStages();
        if (mode == ViewMode.Stages) _stages.Select(_selectedID);
        SyncState();
    }

    private void SyncState()
    {
        var count = _nodes.Count(n => n.Kind == "agent");
        _state.Text = _sessionID == null ? "选择一个会话以查看子任务编排。" : _refreshFailed ?
            (_hasSnapshot ? "刷新失败，正在显示上次结果。" : "无法读取子任务编排，请刷新重试。") : !_hasSnapshot ? "正在读取子任务编排…" :
            count == 0 ? "本会话还没有子任务。" : HasFilter ? (_matchCount == 0 ? "没有匹配的子任务或编排。" : $"{_matchCount} 项匹配 · 保留上级链路") :
            $"{_nodes.Count(n => n.Kind == "run")} 次编排 · {count} 项子任务 · {_nodes.Count(n => n.Kind == "agent" && n.IsBusy)} 项进行中";
        var hasResults = count > 0 && _graphNodes.Length > 1;
        _graphHost.IsVisible = hasResults && _mode == ViewMode.Graph;
        _stages.IsVisible = hasResults && _mode == ViewMode.Stages;
        _list.IsVisible = hasResults && _mode == ViewMode.Tree;
        _fit.IsEnabled = _graphHost.IsVisible;
        _search.IsEnabled = _active.IsEnabled = _issues.IsEnabled = _hasSnapshot;
    }

    private static string Subtitle(AIOrchestrationNode node)
    {
        var kind = node.Kind switch { "main" => "主会话", "run" => node.Operation switch
        {
            "Spawn" => "派发", "Fanout" => "并行", "GroupChat" => "多轮协作", "Handoff" => "交接", "ContinueAgent" => "续接", _ => "编排",
        }, "phase" => "阶段", _ => "子任务" };
        var status = node.Status switch
        {
            "running" or "approved" => "运行中", "waiting" => "等待中", "completed" => "已完成", "failed" => "失败",
            "interrupted" or "cancelled" => "已中断", "rejected" or "denied" => "已拒绝", _ => null,
        };
        return status == null ? kind : $"{kind} · {status}";
    }

    private static string StatusBrush(AIOrchestrationNode node) => node.Status switch
    {
        "completed" => "SuccessFgBrush", "running" or "approved" => "InfoFgBrush", "failed" or "rejected" or "denied" => "DangerFgBrush",
        "waiting" or "interrupted" or "cancelled" => "WarningFgBrush", _ => "FgSecondaryBrush",
    };

    private static Icon StatusIcon(AIOrchestrationNode node) => node.Status switch
    {
        "completed" => Icon.CheckmarkCircle, "running" or "approved" => Icon.ArrowSync,
        "failed" or "rejected" or "denied" => Icon.DismissCircle,
        "interrupted" or "cancelled" => Icon.RecordStop, "waiting" => Icon.Clock,
        _ => node.Kind == "main" ? Icon.Chat : Icon.Flowchart,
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
