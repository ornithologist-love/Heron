using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Heron.ClientControls.Files;

public sealed record WorkspaceFileEntry(string FullPath, string Name, bool IsDirectory, string? Status = null);
public sealed record WorkspaceFileRow(WorkspaceFileEntry Entry, int Level, bool Expanded);

/// <summary>HeronSourceControl's virtualized project tree. Consumers supply roots, enumeration and commands.</summary>
public sealed class WorkspaceFileTree : UserControl
{
    private readonly ListBox _list;
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 6), TextWrapping = TextWrapping.Wrap };
    private readonly HashSet<string> _expanded = new(PathComparer);
    private readonly Uri _style = new("avares://Heron.ClientControls/Themes/WorkspaceFileTree.axaml");
    private ContextMenu? _menu;
    private WorkspaceFileRow? _pressed;
    private Point _pressPoint;
    private IReadOnlyList<WorkspaceFileEntry> _roots = [];
    private CancellationTokenSource? _refresh;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public WorkspaceFileTree()
    {
        Styles.Add(new StyleInclude(_style) { Source = _style });
        _list = new ListBox
        {
            Classes = { "workspaceFileTree" },
            // VirtualizingStackPanel can measure a recycled container before it is rebound.
            ItemTemplate = new FuncDataTemplate(value => value is WorkspaceFileRow,
                (value, _) => value is WorkspaceFileRow row ? CreateRow(row) : null),
        };
        AutomationProperties.SetName(_list, "工作区文件树");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        Content = new DockPanel { Children = { _status, _list } };
        DockPanel.SetDock(_status, Dock.Top);
        SetStatus(null);
        _list.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
        _list.AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, true);
        _list.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, true);
        DetachedFromVisualTree += (_, _) => { _refresh?.Cancel(); _menu?.Close(); };
        AttachedToVisualTree += (_, _) => _ = RefreshAsync();
    }

    public required Func<WorkspaceFileEntry, CancellationToken, Task<IReadOnlyList<WorkspaceFileEntry>>> ListChildren { get; init; }
    public required Func<WorkspaceFileEntry, Task> OpenFile { get; init; }
    public Func<WorkspaceFileRow, IEnumerable<Control>>? MenuItems { get; set; }
    public Func<WorkspaceFileRow, IBrush?>? ForegroundFor { get; init; }
    public string UnavailableMessage { get; init; } = "部分目录无法读取。";

    public void SetRoots(IReadOnlyList<WorkspaceFileEntry> roots, IEnumerable<string>? expandDescendants = null)
    {
        if (_roots.SequenceEqual(roots)) return;
        _refresh?.Cancel();
        _menu?.Close();
        _expanded.Clear();
        _roots = roots;
        foreach (var root in roots) _expanded.Add(root.FullPath);
        if (expandDescendants != null) _expanded.UnionWith(expandDescendants);
        _list.ItemsSource = null;
    }

    public void SetStatus(string? text) { _status.Text = text; _status.IsVisible = !string.IsNullOrEmpty(text); }

    public async Task RefreshAsync()
    {
        _refresh?.Cancel();
        using var refresh = new CancellationTokenSource();
        _refresh = refresh;
        var expanded = _expanded.ToHashSet(PathComparer);
        var selected = (_list.SelectedItem as WorkspaceFileRow)?.Entry.FullPath;
        var rows = new List<WorkspaceFileRow>();
        bool unavailable = false;
        async Task Add(WorkspaceFileEntry entry, int depth)
        {
            refresh.Token.ThrowIfCancellationRequested();
            var open = entry.IsDirectory && expanded.Contains(entry.FullPath);
            rows.Add(new(entry, depth, open));
            if (!open) return;
            IReadOnlyList<WorkspaceFileEntry> children;
            try { children = await ListChildren(entry, refresh.Token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException)
            { unavailable = true; return; }
            foreach (var child in children.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, PathComparer))
                await Add(child, depth + 1);
        }

        try
        {
            if (_roots.Count == 0) return;
            foreach (var root in _roots) await Add(root, 0);
            if (refresh.IsCancellationRequested) return;
            _list.ItemsSource = rows;
            if (selected != null) _list.SelectedItem = rows.FirstOrDefault(x => PathComparer.Equals(x.Entry.FullPath, selected));
            SetStatus(unavailable ? UnavailableMessage : null);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_refresh, refresh)) _refresh = null; }
    }

    public Task CollapseAllAsync() { _expanded.Clear(); return RefreshAsync(); }

    public Task ToggleAsync(WorkspaceFileRow row)
    {
        if (!row.Entry.IsDirectory) return OpenFile(row.Entry);
        if (!_expanded.Remove(row.Entry.FullPath)) _expanded.Add(row.Entry.FullPath);
        return RefreshAsync();
    }

    private Control CreateRow(WorkspaceFileRow row)
    {
        var name = new TextBlock
        {
            Text = row.Entry.Name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = row.Level == 0 ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (ForegroundFor?.Invoke(row) is { } brush) name.Foreground = brush;
        else name.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgPrimaryBrush"));
        var icon = row.Entry.IsDirectory ? WorkspaceFileIcon.Folder(!row.Expanded) : WorkspaceFileIcon.For(row.Entry.Name);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("16,21,*,Auto"), Height = 25,
            Margin = new Thickness(13 * row.Level + 2, 0, 0, 0),
        };
        if (row.Entry.IsDirectory) grid.Children.Add(WorkspaceFileIcon.Chevron(!row.Expanded));
        Grid.SetColumn(icon, 1);
        Grid.SetColumn(name, 2);
        grid.Children.Add(icon);
        grid.Children.Add(name);
        if (row.Entry.Status is { Length: > 0 } status)
        {
            var badge = GitHistoryLayout.Label(status, status switch
            {
                "A" or "C" => "SuccessFgBrush", "D" => "DangerFgBrush", "R" => "WarningFgBrush", _ => "FgLinkBrush",
            }, 11.5, true);
            badge.Width = 22;
            badge.TextAlignment = TextAlignment.Center;
            Grid.SetColumn(badge, 3);
            grid.Children.Add(badge);
        }
        ToolTip.SetTip(grid, row.Entry.FullPath);
        return grid;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        var pressed = e.GetCurrentPoint(_list).Properties;
        if (e.Source is not Visual visual || visual.FindAncestorOfType<ListBoxItem>(true)?.Content is not WorkspaceFileRow row) return;
        if (pressed.IsRightButtonPressed)
        {
            _list.SelectedItem = row;
            ShowMenu(row, PlacementMode.Pointer);
            return;
        }
        if (!pressed.IsLeftButtonPressed || e.KeyModifiers != KeyModifiers.None) return;
        _list.SelectedItem = row;
        if (e.ClickCount != 1) return;
        _pressed = row;
        _pressPoint = e.GetPosition(_list);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var row = _pressed;
        _pressed = null;
        var delta = e.GetPosition(_list) - _pressPoint;
        if (row != null && e.InitialPressMouseButton == MouseButton.Left &&
            Math.Abs(delta.X) <= 6 && Math.Abs(delta.Y) <= 6 && _list.Items.Contains(row))
            _ = InvokeAsync(() => ToggleAsync(row));
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_list.SelectedItem is not WorkspaceFileRow row) return;
        if (e.Key == Key.Apps || e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift)
        {
            ShowMenu(row, PlacementMode.BottomEdgeAlignedLeft);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Enter || row.Entry.IsDirectory &&
            (e.Key == Key.Right && !row.Expanded || e.Key == Key.Left && row.Expanded))
        {
            _ = InvokeAsync(() => ToggleAsync(row));
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            var index = _list.SelectedIndex;
            if (e.Key == Key.Left)
                while (--index >= 0 && _list.Items[index] is WorkspaceFileRow parent && parent.Level >= row.Level) { }
            else if (row.Expanded && index + 1 < _list.ItemCount && _list.Items[index + 1] is WorkspaceFileRow child && child.Level > row.Level) index++;
            if (index < 0) return;
            _list.SelectedIndex = index;
            _list.ScrollIntoView(index);
            _list.ContainerFromIndex(index)?.Focus();
            e.Handled = true;
        }
    }

    private void ShowMenu(WorkspaceFileRow row, PlacementMode placement)
    {
        if (MenuItems?.Invoke(row).ToArray() is not { Length: > 0 } items) return;
        _menu?.Close();
        var menu = new ContextMenu { Classes = { "workspaceFileMenu" }, ItemsSource = items, Placement = placement };
        menu.Styles.Add(new StyleInclude(_style) { Source = _style });
        _menu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; };
        menu.Open(_list.ContainerFromIndex(_list.SelectedIndex) as Control ?? _list);
    }

    private async Task InvokeAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException)
        { SetStatus(error.Message); }
    }
}
