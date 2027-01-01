using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls.Chrome;

namespace Heron.ClientFramework.Shell;

/// <summary>Left navigation, workspace and account area owned by a ShellWindow.</summary>
public sealed partial class ShellSidecar : Border
{
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ReorderHold = TimeSpan.FromMilliseconds(450);

    private ShellWindow _window = null!;
    private ShellThemeMenuItem? _themeEntry;
    private DateTime _userMenuClosedAt = DateTime.MinValue;

    public ShellSidecar() => InitializeComponent();

    private EventHandler<AvaloniaPropertyChangedEventArgs>? _itemsChanged;

    internal void Attach(ShellWindow window, EventHandler<AvaloniaPropertyChangedEventArgs> itemsChanged)
    {
        _window = window;
        _itemsChanged = itemsChanged;
        _window.UserMenuItems.CollectionChanged += MenuChanged;
        InitializeComponentState();
    }

    private void MenuChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        ComposeUserMenu();

#if DEBUG
    private Panel? _menu;
    private ListBox? _boundNavigation;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ChildProperty) DisconnectNavigation();
        base.OnPropertyChanged(change);
    }

    private void DisconnectNavigation()
    {
        if (_boundNavigation is not { } list) return;
        list.PropertyChanged -= _itemsChanged;
        list.SelectionChanged -= NavigationChanged;
        _boundNavigation = null;
    }

    internal void Detach()
    {
        DisconnectNavigation();
        UserMenuPopup.IsOpen = false;
        DetachState();
        _window.UserMenuItems.CollectionChanged -= MenuChanged;
        _menu?.Children.Clear();
        _menu = null;
        _themeEntry = null;
        _itemsChanged = null;
        // HotAvalonia may still repopulate a detached sidecar until the next GC.
        _window = null!;
    }
#endif

    private void InitializeComponentState()
    {
        if (_window == null) return;
#if DEBUG
        _menu?.Children.Clear();
        _menu = UserMenuEntries;
        _boundNavigation = NavigationList;
#endif
        NavigationList.PropertyChanged += _itemsChanged;
        NavigationList.SelectionChanged += NavigationChanged;
        UserMenuHeader.DataContext = _window;
        UserMenuButton.Click += (_, _) => ToggleUserMenu();
        UserMenuPopup.Closed += (_, _) => _userMenuClosedAt = DateTime.UtcNow;
        UserMenuEntries.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is MenuCardItem { ClosesMenu: true }) UserMenuPopup.IsOpen = false;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        NavigationList.AddHandler(PointerPressedEvent, NavigationPressed, RoutingStrategies.Tunnel);
        NavigationList.AddHandler(PointerMovedEvent, NavigationMoved, RoutingStrategies.Tunnel);
        NavigationList.AddHandler(PointerReleasedEvent, NavigationReleased, RoutingStrategies.Tunnel);
        NavigationList.PointerCaptureLost += (_, _) => ResetDrag();
        ComposeUserMenu();
    }

    private void NavigationChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Detaching a list clears its selection. Only a positive selection navigates the host.
        if (sender is ListBox { SelectedItem: { } item } && ReferenceEquals(sender, e.Source) &&
            _window != null && !ReferenceEquals(_window.SelectedNavigationItem, item))
            _window.SetCurrentValue(ShellWindow.SelectedNavigationItemProperty, item);
    }

    internal Control UserChipAnchor => UserChipPanel;
    internal Popup UserMenu => UserMenuPopup;
    internal void AttachState() => _themeEntry?.Attach(_window.State);

    internal void DetachState()
    {
        ResetDrag();
        _themeEntry?.Detach();
    }

    private void ComposeUserMenu()
    {
        _themeEntry?.Detach();
        UserMenuEntries.Children.Clear();
        var entries = ShellMenuSlots.Compose<Control>(_window.UserMenuItems,
            entry => entry is ShellThemeMenuItem, () => new ShellThemeMenuItem());
        _themeEntry = entries.OfType<ShellThemeMenuItem>().First();
        _themeEntry.Attach(_window.State);
        UserMenuEntries.Children.AddRange(entries);
    }

    private void ToggleUserMenu()
    {
        // A light-dismiss click on the chip closes the menu first; that same click must not reopen it.
        if (!UserMenuPopup.IsOpen && DateTime.UtcNow - _userMenuClosedAt < ReopenGuard) return;
        UserMenuPopup.IsOpen = !UserMenuPopup.IsOpen;
    }

    // Long-press reordering of a pinned sidebar; a short press selects the entry.
    private IDisposable? _holdTimer;
    private object? _pressedItem;
    private ListBoxItem? _dragVisual;
    private Point _pressPoint;
    private bool _dragging;
    private bool _moved;

    private bool CanReorder => _window.CanReorderNavigation && _window.State.IsSidebarPinnedExpanded;

    private static ListBoxItem? ItemAt(ListBox list, Point position) => list.GetVisualDescendants().OfType<ListBoxItem>()
        .FirstOrDefault(item => item.IsEffectivelyVisible && item.TranslatePoint(default, list) is { } origin && new Rect(origin, item.Bounds.Size).Contains(position));

    private void NavigationPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CanReorder || !e.GetCurrentPoint(NavigationList).Properties.IsLeftButtonPressed) return;
        var item = ItemAt(NavigationList, e.GetPosition(NavigationList));
        if (item?.DataContext is not { } model) return;
        ResetDrag();
        _pressedItem = model;
        _pressPoint = e.GetPosition(NavigationList);
        e.Pointer.Capture(NavigationList);
        e.Handled = true;
        _holdTimer = DispatcherTimer.RunOnce(() =>
        {
            if (_pressedItem == null || !CanReorder) return;
            _dragging = true;
            _dragVisual = item;
            item.Classes.Add("reordering");
            NavigationList.Cursor = new Cursor(StandardCursorType.SizeAll);
        }, ReorderHold);
    }

    private void NavigationMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedItem == null) return;
        if (!CanReorder) { ResetDrag(); e.Pointer.Capture(null); return; }
        var position = e.GetPosition(NavigationList);
        if (!_dragging)
        {
            if (Math.Abs(position.X - _pressPoint.X) + Math.Abs(position.Y - _pressPoint.Y) > 6) { ResetDrag(); e.Pointer.Capture(null); }
            return;
        }
        if (ItemAt(NavigationList, position)?.DataContext is { } target && !ReferenceEquals(target, _pressedItem))
        {
            var selected = _window.SelectedNavigationItem;
            _window.MoveNavigationItem(_pressedItem, target);
            _window.SelectedNavigationItem = selected;
            _moved = true;
        }
        e.Handled = true;
    }

    private void NavigationReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressedItem == null) return;
        if (!_dragging) _window.SelectedNavigationItem = _pressedItem;
        if (_moved) _window.CommitNavigationOrder();
        ResetDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    internal void ResetDrag()
    {
        _holdTimer?.Dispose(); _holdTimer = null;
        _dragVisual?.Classes.Remove("reordering"); _dragVisual = null;
        _pressedItem = null; _dragging = false; _moved = false;
        NavigationList.Cursor = null;
    }
}
