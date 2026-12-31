using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Heron.ClientControls.Tabs;

public sealed class WorkspaceTabStrip : UserControl
{
    // Place tabs side by side with no gaps. Use background colors to distinguish editor-style tabs.
    private readonly StackPanel tabPanel = new() { Orientation = Orientation.Horizontal, Spacing = 0 };
    private readonly ScrollViewer scroller;
    private readonly DispatcherTimer dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private WorkspaceTab? selectedTab;
    private WorkspaceTab? pressedTab;
    private IPointer? pointer;
    private Point pressPosition;
    private Point pointerPosition;
    private bool dragging;
    private bool changedOrder;

    public WorkspaceTabStrip()
    {
        scroller = new ScrollViewer
        {
            Content = tabPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Content = scroller;
        tabPanel.AddHandler(PointerPressedEvent, OnTabPressed, RoutingStrategies.Tunnel);
        tabPanel.AddHandler(PointerMovedEvent, OnTabMoved, RoutingStrategies.Tunnel);
        tabPanel.AddHandler(PointerReleasedEvent, OnTabReleased, RoutingStrategies.Tunnel);
        tabPanel.PointerCaptureLost += (_, _) => CancelDrag();
        DetachedFromVisualTree += (_, _) => CancelDrag();
        dragTimer.Tick += OnDragTick;
    }

    public IReadOnlyList<WorkspaceTab> Tabs => tabPanel.Children.Cast<WorkspaceTab>().ToArray();

    public WorkspaceTab? SelectedTab
    {
        get => selectedTab;
        set
        {
            if (value != null && !tabPanel.Children.Contains(value))
                throw new ArgumentException("The tab does not belong to this strip.", nameof(value));
            if (ReferenceEquals(selectedTab, value)) return;
            selectedTab?.Classes.Remove("selected");
            selectedTab = value;
            selectedTab?.Classes.Add("selected");
            SelectionChanged?.Invoke(value);
        }
    }

    public bool IsPointerInteractionActive => pressedTab != null;

    public event Action<WorkspaceTab?>? SelectionChanged;
    public event Action<WorkspaceTab>? TabActivated;
    public event Action<WorkspaceTab>? TabDoubleClicked;
    public event Action? OrderChanged;

    public void Add(WorkspaceTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (tabPanel.Children.Contains(tab)) return;
        tabPanel.Children.Add(tab);
        tab.SelectButton.Click += OnSelectButtonClicked;
    }

    public void Remove(WorkspaceTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!tabPanel.Children.Contains(tab)) return;
        if (ReferenceEquals(pressedTab, tab)) CancelDrag();
        tab.SelectButton.Click -= OnSelectButtonClicked;
        tabPanel.Children.Remove(tab);
        if (ReferenceEquals(selectedTab, tab)) SelectedTab = null;
    }

    public bool IsTabAt(Point position)
    {
        return this.TranslatePoint(position, scroller) is { } viewportPoint
            && new Rect(scroller.Bounds.Size).Contains(viewportPoint)
            && this.TranslatePoint(position, tabPanel) is { } tabPoint
            && TabAt(tabPoint) != null;
    }

    public void CancelDrag()
    {
        var capturedPointer = pointer;
        var notifyOrder = changedOrder;
        pointer = null;
        pressedTab?.Classes.Remove("dragging");
        pressedTab?.Classes.Remove("pressed");
        pressedTab = null;
        dragging = false;
        changedOrder = false;
        dragTimer.Stop();
        tabPanel.Cursor = null;
        if (capturedPointer?.Captured == tabPanel) capturedPointer.Capture(null);
        if (notifyOrder) OrderChanged?.Invoke();
    }

    private WorkspaceTab? TabAt(Point position) =>
        tabPanel.Children.OfType<WorkspaceTab>().FirstOrDefault(tab => tab.Bounds.Contains(position));

    private void OnSelectButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button &&
            tabPanel.Children.OfType<WorkspaceTab>().FirstOrDefault(tab => ReferenceEquals(tab.SelectButton, button)) is { } tab)
        {
            SelectedTab = tab;
            Activate(tab);
        }
    }

    private void Activate(WorkspaceTab tab)
    {
        if (!tabPanel.Children.Contains(tab)) return;
        tab.BringIntoView();
        TabActivated?.Invoke(tab);
    }

    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(tabPanel).Properties.IsLeftButtonPressed ||
            TabAt(e.GetPosition(tabPanel)) is not { } tab) return;
        for (var visual = e.Source as Visual; visual != null && visual != tab; visual = visual.GetVisualParent())
            if (visual is Button button && button != tab.SelectButton) return;

        CancelDrag();
        SelectedTab = tab;
        e.Handled = true;
        if (!tabPanel.Children.Contains(tab)) return;
        if (e.ClickCount == 2)
        {
            TabDoubleClicked?.Invoke(tab);
            return;
        }

        pressedTab = tab;
        tab.Classes.Add("pressed");
        pointer = e.Pointer;
        pressPosition = pointerPosition = e.GetPosition(scroller);
        // The panel keeps capture when its child header moves.
        pointer.Capture(tabPanel);
    }

    private void OnTabMoved(object? sender, PointerEventArgs e)
    {
        if (pressedTab == null || e.Pointer != pointer) return;
        pointerPosition = e.GetPosition(scroller);
        if (!dragging && Math.Abs(pointerPosition.X - pressPosition.X) >= 6)
        {
            dragging = true;
            pressedTab.Classes.Add("dragging");
            tabPanel.Cursor = new Cursor(StandardCursorType.SizeWestEast);
            dragTimer.Start();
        }
        if (dragging) ReorderTabAtPointer();
        e.Handled = true;
    }

    private void OnTabReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (pressedTab is not { } tab || e.Pointer != pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        CancelDrag();
        Activate(tab);
        e.Handled = true;
    }

    private void OnDragTick(object? sender, EventArgs e)
    {
        if (!dragging || !IsPointerWithinStripHeight) return;
        var delta = pointerPosition.X < 24 ? -16 : pointerPosition.X > scroller.Bounds.Width - 24 ? 16 : 0;
        if (delta != 0)
        {
            var offset = Math.Clamp(scroller.Offset.X + delta, 0,
                Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width));
            scroller.Offset = new Vector(offset, 0);
        }
        ReorderTabAtPointer();
    }

    private bool IsPointerWithinStripHeight => pointerPosition.Y >= 0 && pointerPosition.Y <= scroller.Bounds.Height;

    private void ReorderTabAtPointer()
    {
        if (pressedTab == null || !IsPointerWithinStripHeight) return;
        var from = tabPanel.Children.IndexOf(pressedTab);
        if (from < 0) return;
        var to = from;
        for (var index = 0; index < tabPanel.Children.Count; index++)
        {
            var tab = tabPanel.Children[index];
            if (index == from || tab.TranslatePoint(default, scroller) is not { } origin) continue;
            var midpoint = origin.X + tab.Bounds.Width / 2;
            if (index < from && pointerPosition.X < midpoint)
            {
                to = index;
                break;
            }
            if (index > from && pointerPosition.X > midpoint) to = index;
        }
        if (to == from) return;
        tabPanel.Children.Move(from, to);
        changedOrder = true;
    }
}
