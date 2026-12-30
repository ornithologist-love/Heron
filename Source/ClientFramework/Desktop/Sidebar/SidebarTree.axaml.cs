using System;
using Avalonia.Media;
using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace Heron.ClientFramework.Shell;

public partial class SidebarTree : UserControl
{
    private ISidebarItem? _dragSource;
    private Point _origin;
    private Panel? _marker;
    private string? _half;

    public SidebarTree()
    {
        InitializeComponent();
        // Match the row before building it. Hidden toolbar buttons still subscribe to styles.
        AddTemplate("Heading", row => row.IsHeading);
        AddTemplate("Empty", row => row.IsEmpty);
        AddTemplate("LeaveArchive", row => row.LeaveArchived);
        AddTemplate("Overflow", row => row.IsOverflow);
        AddHandler(PointerPressedEvent, StartDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, MoveDrag, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, EndDrag, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, _) => ClearDrag();
    }

    private void AddTemplate(string key, Func<ISidebarItem, bool> matches)
    {
        var template = (IDataTemplate)Resources[key]!;
        RowList.DataTemplates.Insert(0, new FuncDataTemplate<ISidebarItem>(
            row => row is not null && matches(row), row => template.Build(row)!, supportsRecycling: true));
    }

    private void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var button = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
        if (button?.DataContext is not ISidebarItem { Draggable: true } row || !button.Classes.Contains("row")) return;
        _dragSource = row;
        _origin = e.GetPosition(this);
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_dragSource is not { } row) return;
        var point = e.GetPosition(this);
        if (e.Pointer.Captured != this)
        {
            if (Math.Abs(point.Y - _origin.Y) < 5) return;
            e.Pointer.Capture(this);
            _dragSource = row;
        }
        Mark(null, null);
        var entry = (this.InputHitTest(point) as Visual)?.FindAncestorOfType<Panel>(includeSelf: true,
            predicate: panel => panel.Classes.Contains("entry"));
        if (entry?.DataContext is not ISidebarItem target || !CanMove(row, target)) return;
        Mark(entry, e.GetPosition(entry).Y < entry.Bounds.Height / 2 ? "before" : "after");
    }

    private void Mark(Panel? entry, string? half)
    {
        if (_half != null) _marker?.Classes.Remove(_half);
        _marker = entry;
        _half = half;
        if (half != null) entry?.Classes.Add(half);
    }

    private void ClearDrag()
    {
        Mark(null, null);
        _dragSource = null;
    }

    private async void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        var source = _dragSource;
        var target = _marker?.DataContext as ISidebarItem;
        var half = _half;
        ClearDrag();
        if (e.Pointer.Captured != this) return;
        e.Handled = true;
        e.Pointer.Capture(null);
        if (source != null && target != null)
            await Dispatch(SidebarActionKind.Move, source, half, target);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != DataContextProperty) return;
        ClearDrag();
        if (change.OldValue is ISidebarSource previous) previous.RevealRequested -= Reveal;
        if (change.NewValue is ISidebarSource current) current.RevealRequested += Reveal;
    }

    private void Reveal(int index)
    {
        var source = DataContext;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(source, DataContext) && index >= 0 && index < RowList.ItemCount)
                RowList.ScrollIntoView(index);
        });
    }

    private void BindHover(object? sender, EventArgs e)
    {
        if (sender is not Button button) return;
        if (button.DataContext is not ISidebarItem { HoverTime: not null } row)
        {
            ToolTip.SetTip(button, null);
            return;
        }
        var panel = new StackPanel { Spacing = 8, MaxWidth = 360 };
        panel.Children.Add(new TextBlock { Text = row.Title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        foreach (var text in new[] { row.HoverPath, row.HoverTime, row.HoverState })
        {
            if (!string.IsNullOrEmpty(text))
                panel.Children.Add(new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        }
        ToolTip.SetTip(button, panel);
    }

    protected virtual Control? RowIcon(ISidebarItem item, bool detail) => null;
    protected virtual bool CanMove(ISidebarItem source, ISidebarItem target) => false;
    protected virtual Task ExecuteAsync(SidebarActionKind action, ISidebarItem? item, string? value, ISidebarItem? target) =>
        Task.CompletedTask;
    protected virtual Task<SidebarMenu?> GetMenuAsync(ISidebarItem item) => Task.FromResult<SidebarMenu?>(null);
    protected virtual void Report(Exception error) => System.Diagnostics.Trace.TraceError(error.ToString());

    private void WorkspaceIconChanged(object? sender, EventArgs e)
    {
        if (sender is ContentControl host)
            host.Content = host.DataContext is ISidebarItem { IsCard: true } row ? RowIcon(row, true) : null;
    }

    private void IconChanged(object? sender, EventArgs e)
    {
        if (sender is ContentControl host)
            host.Content = host.DataContext is ISidebarItem { IsEntry: true } row ? RowIcon(row, false) : null;
    }

    private async Task Dispatch(SidebarActionKind action, ISidebarItem? item = null, string? value = null,
        ISidebarItem? target = null)
    {
        try { await ExecuteAsync(action, item, value, target); }
        catch (Exception error) { Report(error); }
    }

    public event EventHandler? ActionRequested;
    private void OpenAction(object? sender, RoutedEventArgs e) => ActionRequested?.Invoke(this, EventArgs.Empty);
    private async void AddWorkspace(object? sender, RoutedEventArgs e) => await Dispatch(SidebarActionKind.Add);

    private async void CreateSession(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ISidebarItem { CanCreate: true } row })
            await Dispatch(SidebarActionKind.Create, row);
    }

    private void ShowViewOptions(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ISidebarItem { ViewOptions: { } options } } button) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var option in options)
        {
            if (option.Type == "separator")
            {
                menu.Items.Add(new Separator());
                continue;
            }
            var item = new MenuItem { Header = option.Label, IsEnabled = option.Type != "label", MinWidth = 200 };
            if (item.IsEnabled)
            {
                Icon? icon = option.Id switch
                {
                    "workspace" => Icon.Folder,
                    "workspace-tree" => Icon.Branch,
                    "flat" => Icon.TextBulletList,
                    "manual" => Icon.ArrowSort,
                    "updated" => Icon.Clock,
                    "hide-archived" => Icon.EyeOff,
                    "show-archived" => Icon.List,
                    "only-archived" => Icon.Archive,
                    _ => null
                };
                if (icon.HasValue) item.Icon = new FluentIcon { Icon = icon.Value, FontSize = 16 };
                var title = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16"), MinWidth = 138 };
                title.Children.Add(new TextBlock { Text = option.Label });
                if (option.Selected)
                {
                    var check = new FluentIcon { Icon = Icon.Checkmark, FontSize = 14 };
                    Grid.SetColumn(check, 1);
                    title.Children.Add(check);
                }
                item.Header = title;
            }
            if (item.IsEnabled) item.Click += async (_, _) => await Dispatch(SidebarActionKind.View, value: option.Id);
            menu.Items.Add(item);
        }
        button.Flyout = menu;
        menu.Closed += (_, _) => button.Flyout = null;
        menu.ShowAt(button);
    }

    private void ShowSearch(object? sender, RoutedEventArgs e)
    {
        RowList.Classes.Set("searching", true);
        SearchBar.IsVisible = true;
        SearchBox.Focus();
    }

    private void CloseSearch(object? sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBar.IsVisible = false;
        RowList.Classes.Set("searching", false);
    }

    private void SearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CloseSearch(sender, e);
    }

    private void QueryChanged(object? sender, TextChangedEventArgs e)
    {
        if (DataContext is ISidebarSource sidebar) sidebar.Search(SearchBox.Text ?? "");
    }

    private async void Shortcut(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ISidebarItem row, Tag: string tool })
            await Dispatch(SidebarActionKind.Shortcut, row, tool);
    }

    private async void RowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Button { DataContext: ISidebarItem { Renamable: true } row })
            await Dispatch(SidebarActionKind.Rename, row);
    }

    private void RowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        OpenMenu(sender);
    }

    private void More(object? sender, RoutedEventArgs e) => OpenMenu(sender);

    private static void PopulateMenu(ItemsControl parent, SidebarMenuItem[] actions, Action<string> select)
    {
        foreach (var action in actions)
        {
            if (action.SeparatorBefore && parent.Items.Count > 0) parent.Items.Add(new Separator());
            var item = new MenuItem { Header = action.Label, IsEnabled = !action.Disabled };
            if (action.Danger) item.Bind(ForegroundProperty, item.GetResourceObservable("TextDangerBrush"));
            if (action.Glyph is { } glyph)
                item.Icon = new FluentIcon { Icon = glyph, FontSize = 16,
                    IconVariant = action.Filled ? IconVariant.Filled : IconVariant.Regular };
            if (action.Children != null) PopulateMenu(item, action.Children, select);
            else item.Click += (_, _) => select(action.Id);
            parent.Items.Add(item);
        }
    }

    private async void OpenMenu(object? sender)
    {
        if (sender is not Button { DataContext: ISidebarItem row } button) return;
        try
        {
            var actions = await GetMenuAsync(row);
            if (actions == null) return;
            if (actions.Items.Length == 0 || !ReferenceEquals(button.DataContext, row) || TopLevel.GetTopLevel(button) == null)
            {
                await actions.Complete(null);
                return;
            }
            var menu = new ContextMenu();
            var chosen = false;
            PopulateMenu(menu, actions.Items, async id =>
            {
                chosen = true;
                try { await actions.Complete(id); }
                catch (Exception error) { Report(error); }
            });
            var entry = button.FindAncestorOfType<Panel>(includeSelf: false, predicate: panel => panel.Classes.Contains("entry"));
            entry?.Classes.Add("menuOpen");
            menu.Closed += (_, _) => Dispatcher.UIThread.Post(async () =>
            {
                entry?.Classes.Remove("menuOpen");
                if (chosen) return;
                try { await actions.Complete(null); }
                catch (Exception error) { Report(error); }
            });
            menu.Open(button);
        }
        catch (Exception error) { Report(error); }
    }

    private async void ToggleChildren(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ISidebarItem row })
            await Dispatch(SidebarActionKind.ToggleChildren, row);
    }

    private async void RowClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ISidebarItem row }) return;
        try
        {
            await ExecuteAsync(SidebarActionKind.Activate, row, null, null);
            if (row.IsEntry && !row.IsWorkspace && !row.Archived && SearchBar.IsVisible) CloseSearch(sender, e);
        }
        catch (Exception error) { Report(error); }
    }
}
