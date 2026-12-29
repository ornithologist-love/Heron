using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Heron.ClientControls.Tabs;

/// <summary>Shared workspace headers; reorder and external docking gestures are opt-in.</summary>
public sealed class WorkspaceHeaderTabStrip : UserControl
{
    private readonly WorkspaceHeaderTabPanel _tabPanel = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer _scroller;
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private WorkspaceHeaderTab? _selectedTab;
    private WorkspaceHeaderTab? _pressedTab;
    private IPointer? _pointer;
    private Point _pressPosition;
    private Point _pointerPosition;
    private bool _dragging;
    private bool _changedOrder;

    public WorkspaceHeaderTabStrip()
    {
        _scroller = new ScrollViewer
        {
            Content = _tabPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Content = _scroller;
        _tabPanel.AddHandler(PointerPressedEvent, OnTabPressed, RoutingStrategies.Tunnel, true);
        _tabPanel.AddHandler(PointerMovedEvent, OnTabMoved, RoutingStrategies.Tunnel, true);
        _tabPanel.AddHandler(PointerReleasedEvent, OnTabReleased, RoutingStrategies.Tunnel, true);
        _scroller.PointerWheelChanged += (_, e) =>
        {
            var maximum = _scroller.Extent.Width - _scroller.Viewport.Width;
            if (maximum <= 0) return;
            _scroller.Offset = new Vector(Math.Clamp(_scroller.Offset.X - (e.Delta.Y + e.Delta.X) * 90, 0, maximum), 0);
            e.Handled = true;
        };
        _tabPanel.PointerCaptureLost += (_, _) => CancelDrag();
        DetachedFromVisualTree += (_, _) => CancelDrag();
        SizeChanged += (_, e) =>
        {
            if (CompressTabs && e.WidthChanged && HasTabOverflow && _selectedTab is { } tab) Reveal(tab);
        };
        _dragTimer.Tick += OnDragTick;
    }

    public IReadOnlyList<WorkspaceHeaderTab> Tabs => _tabPanel.Children.OfType<WorkspaceHeaderTab>().ToArray();
    public bool AllowReorder { get; init; }
    public bool AllowDocking { get; init; }
    public bool RevealSelection { get; init; }
    public bool CompressTabs { get; init; }
    public bool HasTabOverflow => _scroller.Extent.Width > _scroller.Viewport.Width + 0.5;
    public bool HasCompressedTabs => CompressTabs && _tabPanel.IsCompressed;

    protected override Size MeasureOverride(Size availableSize)
    {
        _tabPanel.SetViewport(CompressTabs ? availableSize.Width : double.PositiveInfinity);
        return base.MeasureOverride(availableSize);
    }

    public WorkspaceHeaderTab? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value != null && !_tabPanel.Children.Contains(value))
                throw new ArgumentException("The tab does not belong to this strip.", nameof(value));
            if (ReferenceEquals(_selectedTab, value)) return;
            if (_selectedTab != null) _selectedTab.IsSelected = false;
            _selectedTab = value;
            UpdateWidthPriority();
            if (value != null) value.IsSelected = true;
            if (value != null) Reveal(value);
            SelectionChanged?.Invoke(value);
        }
    }

    private void UpdateWidthPriority()
    {
        // The pressed tab and its neighbors must not resize under the pointer
        // when activating a compressed tab starts a drag.
        if (!CompressTabs || _pressedTab != null || _tabPanel.Active == _selectedTab) return;
        _tabPanel.Active = _selectedTab;
        _tabPanel.InvalidateMeasure();
    }

    private void Reveal(WorkspaceHeaderTab tab)
    {
        if (RevealSelection)
            Dispatcher.UIThread.Post(() => { if (ReferenceEquals(tab, _selectedTab) && _pressedTab == null) tab.BringIntoView(); }, DispatcherPriority.Loaded);
    }

    public event Action<WorkspaceHeaderTab?>? SelectionChanged;
    public event Action? OrderChanged;
    public event Action<WorkspaceHeaderTab, Point>? TabDragMoved;
    public event Action<WorkspaceHeaderTab, Point>? TabDragCompleted;
    public event Action? TabDragCancelled;

    public void Add(WorkspaceHeaderTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (_tabPanel.Children.Contains(tab)) return;
        _tabPanel.Children.Add(tab);
        tab.SelectButton.Click += OnSelectButtonClicked;
    }

    public void Remove(WorkspaceHeaderTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!_tabPanel.Children.Contains(tab)) return;
        if (ReferenceEquals(_pressedTab, tab)) CancelDrag();
        tab.SelectButton.Click -= OnSelectButtonClicked;
        _tabPanel.Children.Remove(tab);
        if (ReferenceEquals(_selectedTab, tab)) SelectedTab = null;
    }

    public void SyncOrder(IReadOnlyList<WorkspaceHeaderTab> tabs)
    {
        for (var index = 0; index < tabs.Count; index++)
        {
            var from = _tabPanel.Children.IndexOf(tabs[index]);
            if (from != index) _tabPanel.Children.Move(from, index);
        }
    }

    public void CancelDrag() => CancelDrag(notifyCancelled: true);

    private void CancelDrag(bool notifyCancelled)
    {
        var captured = _pointer;
        var notifyOrder = _changedOrder;
        var wasDragging = _dragging;
        _pointer = null;
        _pressedTab = null;
        UpdateWidthPriority();
        _dragging = false;
        _changedOrder = false;
        _dragTimer.Stop();
        _tabPanel.Cursor = null;
        if (captured?.Captured == _tabPanel) captured.Capture(null);
        if (notifyOrder) OrderChanged?.Invoke();
        if (wasDragging && notifyCancelled) TabDragCancelled?.Invoke();
    }

    private WorkspaceHeaderTab? TabAt(PointerEventArgs e)
    {
        for (var visual = e.Source as Visual; visual != null && visual != _tabPanel; visual = visual.GetVisualParent())
            if (visual is WorkspaceHeaderTab tab) return tab;
        return TabAt(e.GetPosition(_tabPanel));
    }

    private WorkspaceHeaderTab? TabAt(Point position) =>
        _tabPanel.Children.OfType<WorkspaceHeaderTab>().FirstOrDefault(tab => tab.Bounds.Contains(position));

    private void OnSelectButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button &&
            _tabPanel.Children.OfType<WorkspaceHeaderTab>().FirstOrDefault(tab => ReferenceEquals(tab.SelectButton, button)) is { } tab)
            SelectedTab = tab;
    }

    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_tabPanel).Properties.IsLeftButtonPressed ||
            TabAt(e) is not { } tab) return;
        for (var visual = e.Source as Visual; visual != null && visual != tab; visual = visual.GetVisualParent())
            if (visual is Button button && button != tab.SelectButton) return;

        if (!AllowReorder && !AllowDocking) return;

        CancelDrag();
        e.Handled = true;
        _pressedTab = tab;
        SelectedTab = tab;
        if (!ReferenceEquals(_pressedTab, tab)) return;
        _pointer = e.Pointer;
        _pressPosition = _pointerPosition = e.GetPosition(_scroller);
        _pointer.Capture(_tabPanel);
    }

    private void OnTabMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedTab == null || e.Pointer != _pointer) return;
        _pointerPosition = e.GetPosition(_scroller);
        var delta = _pointerPosition - _pressPosition;
        if (!_dragging && (Math.Abs(delta.X) >= 6 || Math.Abs(delta.Y) >= 6))
        {
            _dragging = true;
            _tabPanel.Cursor = new Cursor(StandardCursorType.SizeWestEast);
            _dragTimer.Start();
        }
        if (_dragging)
        {
            var tab = _pressedTab;
            ReorderTabAtPointer();
            if (AllowDocking) TabDragMoved?.Invoke(tab, e.GetPosition(this));
        }
        e.Handled = true;
    }

    private void OnTabReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressedTab is not { } tab || e.Pointer != _pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        var position = e.GetPosition(this);
        var dragged = _dragging;
        CancelDrag(notifyCancelled: false);
        if (dragged && AllowDocking) TabDragCompleted?.Invoke(tab, position);
        if (ReferenceEquals(tab, _selectedTab)) Reveal(tab);
        e.Handled = true;
    }

    private void OnDragTick(object? sender, EventArgs e)
    {
        if (!_dragging || !IsPointerWithinStripHeight) return;
        var delta = _pointerPosition.X < 24 ? -16 : _pointerPosition.X > _scroller.Bounds.Width - 24 ? 16 : 0;
        if (delta != 0)
        {
            var offset = Math.Clamp(_scroller.Offset.X + delta, 0,
                Math.Max(0, _scroller.Extent.Width - _scroller.Viewport.Width));
            _scroller.Offset = new Vector(offset, 0);
        }
        ReorderTabAtPointer();
    }

    private bool IsPointerWithinStripHeight => _pointerPosition.Y >= 0 && _pointerPosition.Y < _scroller.Bounds.Height;

    private void ReorderTabAtPointer()
    {
        if (!AllowReorder || _pressedTab == null || !IsPointerWithinStripHeight || _pointerPosition.X < 0 || _pointerPosition.X >= _scroller.Bounds.Width) return;
        var from = _tabPanel.Children.IndexOf(_pressedTab);
        if (from < 0) return;
        var to = from;
        for (var index = 0; index < _tabPanel.Children.Count; index++)
        {
            var tab = _tabPanel.Children[index];
            if (index == from || tab.TranslatePoint(default, _scroller) is not { } origin) continue;
            var midpoint = origin.X + tab.Bounds.Width / 2;
            if (index < from && _pointerPosition.X < midpoint)
            {
                to = index;
                break;
            }
            if (index > from && _pointerPosition.X > midpoint) to = index;
        }
        if (to == from) return;
        _tabPanel.Children.Move(from, to);
        _changedOrder = true;
    }
}
