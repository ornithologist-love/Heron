using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Controls.Presenters;
using global::Avalonia.Controls.Templates;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Media;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;

namespace Heron.Pregel.Avalonia.Views;

public sealed partial class AutomationFlowView : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<AutomationStepItemViewModel>?> StepsProperty =
        AvaloniaProperty.Register<AutomationFlowView, IReadOnlyList<AutomationStepItemViewModel>?>(nameof(Steps));
    public static readonly StyledProperty<bool> NodeModeProperty =
        AvaloniaProperty.Register<AutomationFlowView, bool>(nameof(NodeMode));

    public IReadOnlyList<AutomationStepItemViewModel>? Steps
    {
        get => GetValue(StepsProperty);
        set => SetValue(StepsProperty, value);
    }

    public bool NodeMode
    {
        get => GetValue(NodeModeProperty);
        set => SetValue(NodeModeProperty, value);
    }

    private readonly List<AutomationStepItemViewModel> _observed = [];
    private readonly List<int> _matches = [];
    private INotifyCollectionChanged? _source;
    private ScrollViewer? _host;
    private AutomationFlowGraph? _graph;
    private bool _attached, _queued;

    public AutomationFlowView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, HandleKeys, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => UpdateToolbar();
        InitializeComponentState();
    }

    private void InitializeComponentState()
    {
        Canvas.ZoomChanged += factor => ZoomLabel.Content = factor.ToString("P0");
        Canvas.SelectionChanged += Inspect;
        Canvas.NodeActivated += Open;
        Toolbar.SizeChanged += UpdateCanvasHeight;
        if (_attached)
        {
            UpdateToolbar();
            BindSteps();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _host = this.FindAncestorOfType<ScrollViewer>();
        if (_host != null) _host.SizeChanged += UpdateCanvasHeight;
        BindSteps();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        if (_host != null) _host.SizeChanged -= UpdateCanvasHeight;
        _host = null;
        StopObserving();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_attached && (change.Property == StepsProperty || change.Property == NodeModeProperty)) BindSteps();
    }

    private void StopObserving()
    {
        if (_source != null) _source.CollectionChanged -= StepsChanged;
        _source = null;
        foreach (var step in _observed) step.TopologyChanged -= QueueRebuild;
        _observed.Clear();
    }

    private void StepsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRebuild();

    private void QueueRebuild()
    {
        // Updates may replace an entire collection in one dispatcher turn.
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_attached && _queued) BindSteps();
            _queued = false;
        });
    }

    private void BindSteps()
    {
        StopObserving();
        _queued = false;
        var steps = Steps ?? [];
        _source = steps as INotifyCollectionChanged;
        if (_source != null) _source.CollectionChanged += StepsChanged;
        IsVisible = steps.Count > 0;
        Stages.ItemsSource = NodeMode ? null : steps;
        var previous = Details.DataContext as AutomationStepItemViewModel;
        _graph = null;
        Inspect(-1);
        if (!NodeMode || steps.Count == 0)
        {
            Canvas.SetGraph([], [], default);
            return;
        }

        Observe(steps);
        _graph = new AutomationFlowGraph(steps);
        var template = (IDataTemplate)Resources["FlowNodeTemplate"]!;
        var controls = _graph.Nodes.Select(n => new ContentPresenter
        {
            Content = n, ContentTemplate = template,
            HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalContentAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch,
        }).ToArray();
        Canvas.SetGraph(controls, _graph.Edges, new Size(236, 52));
        Summary.Text = $"{controls.Length} 个节点 · {_graph.Edges.Count} 条连接";
        RecoveryLegend.IsVisible = _graph.Edges.Any(edge => edge.Conditional);
        UpdateToolbar();
        Search();
        if (previous != null && string.IsNullOrWhiteSpace(FindBox.Text))
            Canvas.SelectNode(_graph.Nodes.FindIndex(n => ReferenceEquals(n.Step, previous)));
    }

    private void Observe(IReadOnlyList<AutomationStepItemViewModel> steps)
    {
        foreach (var step in steps)
        {
            _observed.Add(step);
            step.TopologyChanged += QueueRebuild;
            if (step.IsStage) Observe(step.Children);
        }
    }

    private void UpdateToolbar()
    {
        bool narrow = Bounds.Width < 540;
        bool stacked = Bounds.Width < 320;
        StageIcon.IsVisible = GraphIcon.IsVisible = Bounds.Width >= 372 || stacked;
        Grid.SetRow(ZoomTools, stacked ? 2 : 0);
        Grid.SetColumn(ZoomTools, stacked ? 0 : 2);
        Grid.SetColumnSpan(ZoomTools, stacked ? 3 : 1);
        ZoomTools.Margin = new Thickness(0, stacked ? 6 : 0, 0, 0);
        Grid.SetRow(FindBox, narrow ? 1 : 0);
        Grid.SetColumn(FindBox, narrow ? 0 : 1);
        Grid.SetColumnSpan(FindBox, narrow ? 3 : 1);
        FindBox.MaxWidth = narrow ? double.PositiveInfinity : 280;
        FindBox.Margin = new Thickness(0, narrow ? 6 : 0, 0, 0);
        Legend.IsVisible = Bounds.Width >= 410;
        Hint.IsVisible = Bounds.Width >= 590;
    }

    private void UpdateCanvasHeight(object? sender, SizeChangedEventArgs e)
    {
        if (_host == null) return;
        // Leave room for the outer margins, legend and a single row of connections.
        // Reserve it even without a selection so the first click never moves the card.
        const double surroundingHeight = 32 + 9 + 32 + 96;
        Canvas.MaxHeight = Math.Clamp(_host.Bounds.Height - Toolbar.Bounds.Height - surroundingHeight, Canvas.MinHeight, 520);
    }

    private void SwitchMode(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AutomationPageViewModel page) page.ShowNodeGraph = sender == GraphButton;
    }

    private void Open(int index)
    {
        if (_graph?.Nodes[index].Step is { CanOpenSubgraph: true } step && DataContext is AutomationPageViewModel page)
            page.OpenSubgraphCommand.Execute(step);
    }

    private void Inspect(int index)
    {
        Neighbors.Children.Clear();
        var node = index >= 0 ? _graph?.Nodes[index] : null;
        Details.IsVisible = node != null;
        Details.DataContext = node?.Step;
        int hit = _matches.IndexOf(index);
        MatchCount.Text = string.IsNullOrWhiteSpace(FindBox.Text) ? "" :
            hit < 0 ? $"{_matches.Count} 项" : $"{hit + 1}/{_matches.Count}";
        if (node == null || _graph == null) return;

        foreach (var edge in _graph.Edges.Where(edge => edge.From == index || edge.To == index))
        {
            bool before = edge.To == index;
            int other = before ? edge.From : edge.To;
            string label = edge.Conditional ? (before ? "恢复来源" : "失败恢复") : before ? "前置" : "后续";
            string title = $"{label} · {_graph.Nodes[other].Step.Title}";
            var jump = new Button
            {
                Classes = { "graphAction" },
                Content = new TextBlock { Text = title, MaxWidth = 192, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            ToolTip.SetTip(jump, title);
            jump.Click += (_, _) => Canvas.SelectNode(other, true);
            Neighbors.Children.Add(jump);
        }
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e) => Search();

    private void Search()
    {
        _matches.Clear();
        if (_graph == null) return;
        string query = FindBox.Text?.Trim() ?? "";
        if (query.Length != 0)
        {
            for (int i = 0; i < _graph.Nodes.Count; ++i)
            {
                var item = _graph.Nodes[i];
                if (item.Step.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.Step.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.Tag.Contains(query, StringComparison.OrdinalIgnoreCase)) _matches.Add(i);
            }
        }
        Canvas.SelectNode(_matches.Count == 0 ? -1 : _matches[0], _matches.Count != 0);
    }

    private void HandleKeys(object? sender, KeyEventArgs e)
    {
        if (_graph == null) return;
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            FindBox.Focus();
            FindBox.SelectAll();
        }
        else if ((e.Key == Key.Enter && FindBox.IsFocused || e.Key == Key.F3) && _matches.Count > 0)
        {
            int current = _matches.IndexOf(Canvas.SelectedIndex);
            int delta = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
            if (current < 0 && delta < 0) current = 0;
            Canvas.SelectNode(_matches[(current + delta + _matches.Count) % _matches.Count], true);
        }
        else if (e.Key == Key.Escape && (Canvas.SelectedIndex >= 0 || FindBox.IsFocused))
        {
            FindBox.Text = "";
            Canvas.SelectNode(-1);
            Canvas.Focus();
        }
        else if (Canvas.IsFocused)
        {
            switch (e.Key)
            {
                case Key.Add or Key.OemPlus: Canvas.Zoom(1.2); break;
                case Key.Subtract or Key.OemMinus: Canvas.Zoom(1 / 1.2); break;
                case Key.D0 or Key.NumPad0: Canvas.Fit(); break;
                case Key.Enter when Canvas.SelectedIndex >= 0: Open(Canvas.SelectedIndex); break;
                default: return;
            }
        }
        else return;
        e.Handled = true;
    }

    private void ClearSelection(object? sender, RoutedEventArgs e) => Canvas.SelectNode(-1);
    private void ZoomIn(object? sender, RoutedEventArgs e) => Canvas.Zoom(1.2);
    private void ZoomOut(object? sender, RoutedEventArgs e) => Canvas.Zoom(1 / 1.2);
    private void ActualSize(object? sender, RoutedEventArgs e) => Canvas.ActualSize();
    private void Fit(object? sender, RoutedEventArgs e) => Canvas.Fit();
}
