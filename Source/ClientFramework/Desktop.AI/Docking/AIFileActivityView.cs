using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using Heron.ClientControls.Text;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class AIFileActivityView : DockPanel, IDisposable
{
    private sealed record Row(string ID, string Kind, string Path, long Time, string Status)
    {
        public override string ToString() => $"{KindLabel(Kind)} {Path}";
    }

    private readonly AIRuntime _runtime;
    private readonly WrapPanel _filters = new() { ItemSpacing = 4, LineSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<string, Button> _filterButtons = new();
    private readonly ListBox _list = new() { Classes = { "workspaceFileTree" }, ClipToBounds = true };
    private readonly TextBlock _state = GitHistoryLayout.Label("", "FgSecondaryBrush", 13);
    private readonly Grid _body = new() { RowDefinitions = new RowDefinitions("*,Auto,0") };
    private readonly Border _preview = new();
    private readonly GridSplitter _divider = GitHistoryLayout.Splitter(false);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private Row[] _rows = [];
    private Row? _selected;
    private string? _sessionID;
    private string? _loadError;
    private string _filter = "all";
    private CancellationTokenSource? _read, _details;
    private bool _updatingList, _disposed, _loaded;

    public AIFileActivityView(AIRuntime runtime, string? sessionID)
    {
        _runtime = runtime;
        _sessionID = sessionID;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _preview.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));

        foreach (var kind in new[] { "all", "write", "edit", "read" })
        {
            var filter = DockChrome.FilterChip(KindLabel(kind));
            filter.Click += (_, _) => { if (_filter != kind) { _filter = kind; RenderRows(); } };
            _filterButtons.Add(kind, filter);
            _filters.Children.Add(filter);
        }
        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, "刷新本轮文件");
        refresh.Click += async (_, _) => await LoadAsync();
        var headerRow = new DockPanel { Children = { refresh, _filters } };
        SetDock(refresh, Dock.Right);
        var header = DockChrome.Toolbar(headerRow, new Thickness(8, 5, 6, 5));
        SetDock(header, Dock.Top);
        Children.Add(header);
        Children.Add(_body);

        _state.HorizontalAlignment = HorizontalAlignment.Center;
        _state.VerticalAlignment = VerticalAlignment.Top;
        _state.Margin = new Thickness(10, 18);
        _state.TextWrapping = TextWrapping.Wrap;
        _state.IsHitTestVisible = false;
        _body.Children.Add(new Grid { Children = { _list, _state } });
        Grid.SetRow(_divider, 1);
        Grid.SetRow(_preview, 2);
        _body.Children.Add(_divider);
        _body.Children.Add(_preview);
        _divider.IsVisible = false;
        AutomationProperties.SetName(_list, "本轮文件操作");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.ItemTemplate = RowTemplate();
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, () =>
        {
            if (_disposed) return;
            _list.ItemTemplate = RowTemplate();
            RenderRows();
        }, typeof(DockChrome));
#endif
        _list.SelectionChanged += (_, _) => { if (!_updatingList) Select(_list.SelectedItem as Row); };
        IsVisible = false;
        _timer.Tick += async (_, _) => { if (IsEffectivelyVisible) await LoadAsync(); else StopPolling(); };
        AttachedToVisualTree += (_, _) => UpdatePolling();
        DetachedFromVisualTree += (_, _) => StopPolling();
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdatePolling(); };
        LayoutUpdated += (_, _) =>
        {
            if (IsEffectivelyVisible != _timer.IsEnabled) UpdatePolling();
        };
        RenderRows();
    }

    public void SetSession(string? sessionID)
    {
        if (_sessionID == sessionID) return;
        _sessionID = sessionID;
        CancelRead();
        Select(null);
        _rows = [];
        _loaded = false;
        _loadError = null;
        RenderRows();
        StopPolling();
        UpdatePolling();
    }

    private void UpdatePolling()
    {
        if (_disposed || !IsEffectivelyVisible || !this.IsAttachedToVisualTree() || _sessionID == null) { StopPolling(); return; }
        if (_timer.IsEnabled) return;
        _timer.Start();
        _ = LoadAsync();
        if (_selected != null) _ = LoadDetailsAsync(_selected);
    }

    private void StopPolling() { _timer.Stop(); CancelRead(); _details?.Cancel(); }
    private void CancelRead() { _read?.Cancel(); _read = null; }

    private async Task LoadAsync()
    {
        if (_disposed || _read != null || !IsEffectivelyVisible || _sessionID is not { Length: > 0 } id) return;
        using var request = new CancellationTokenSource();
        _read = request;
        try
        {
            var data = await _runtime.DockFileActivityAsync(id, null, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var rows = (data["entries"] as JsonArray)?.OfType<JsonObject>().Select(o => new Row(
                Text(o["id"]) ?? "", Text(o["kind"]) ?? "", Text(o["path"]) ?? "", o["time"]?.GetValue<long>() ?? 0,
                Text(o["status"]) ?? "")).ToArray() ?? [];
            var changed = !_loaded || _loadError != null || !_rows.SequenceEqual(rows);
            _loaded = true;
            _loadError = null;
            if (!changed) return;
            _rows = rows;
            RenderRows();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException or TaskCanceledException)
        { if (!request.IsCancellationRequested) { _loadError = "无法读取文件操作。请刷新重试。"; RenderRows(); } }
        finally { if (ReferenceEquals(_read, request)) _read = null; }
    }

    private void RenderRows()
    {
        foreach (var (key, button) in _filterButtons)
        {
            var label = $"{KindLabel(key)} {(key == "all" ? _rows.Length : _rows.Count(row => row.Kind == key))}";
            button.Content = label;
            DockChrome.SetFilterSelected(button, key == _filter, label);
        }
        var visible = _filter == "all" ? _rows : _rows.Where(row => row.Kind == _filter).ToArray();
        var selected = visible.FirstOrDefault(row => row.ID == _selected?.ID);
        _updatingList = true;
        _list.ItemsSource = visible;
        _list.SelectedItem = selected;
        _updatingList = false;
        _state.Text = _loadError ?? (_sessionID == null ? "请选择一个工作区会话。" : !_loaded ? "正在读取文件操作…" : _rows.Length == 0
            ? "本会话还没有文件操作" : visible.Length == 0 ? "没有符合筛选条件的文件操作" : "");
        if (selected != _selected) Select(selected);
    }

    private void Select(Row? row)
    {
        _details?.Cancel();
        _selected = row;
        if (row == null)
        {
            _preview.Child = null;
            _divider.IsVisible = false;
            _body.RowDefinitions[2].Height = new GridLength(0);
            return;
        }
        if (!IsEffectivelyVisible) return;
        if (!_divider.IsVisible) _body.RowDefinitions[2].Height = new GridLength(.75, GridUnitType.Star);
        _divider.IsVisible = true;
        _ = LoadDetailsAsync(row);
    }

    private async Task LoadDetailsAsync(Row row)
    {
        if (_disposed || _sessionID is not { } id) return;
        _details?.Cancel();
        using var request = new CancellationTokenSource();
        _details = request;
        var close = WorkspaceHeaderTab.Tool(Icon.Dismiss, "关闭文件操作预览", 12);
        close.Click += (_, _) => _list.SelectedItem = null;
        var title = GitHistoryLayout.Label(row.Path, "FgPrimaryBrush", 12, true);
        var heading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { WorkspaceFileIcon.For(row.Path), title },
        };
        ToolTip.SetTip(heading, row.Path);
        var headerRow = new DockPanel { Children = { close, heading } };
        SetDock(close, Dock.Right);
        var header = DockChrome.Toolbar(headerRow, new Thickness(10, 4, 6, 4));
        SetDock(header, Dock.Top);
        var content = new ContentControl
        {
            Content = new Border { Padding = new Thickness(12, 10), Child = GitHistoryLayout.Label("正在读取预览…", "FgSecondaryBrush", 12.5) },
        };
        _preview.Child = new DockPanel { Children = { header, content } };
        try
        {
            var data = await _runtime.DockFileActivityAsync(id, row.ID, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var before = Text(data["before"]);
            var after = Text(data["after"]);
            var failure = Text(data["error"]);
            var patch = data["isPatch"]?.GetValue<bool>() == true;
            if (failure != null || row.Status is "failed" or "interrupted")
                content.Content = Code(failure ?? "操作未完成。", null);
            else if (row.Status == "running") content.Content = Code("操作进行中…", null);
            else if (before != null && after != null) content.Content = Comparison(before, after, row.Path);
            else if (after != null) content.Content = Code(row.Kind == "read" ? CleanRead(after) : after, patch ? "change.diff" : row.Path);
            else content.Content = Code("没有记录可预览的内容。", null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException or TaskCanceledException)
        { if (!request.IsCancellationRequested) content.Content = Code("无法加载此操作的预览。", null); }
        finally { if (ReferenceEquals(_details, request)) _details = null; }
    }

    private static Control Comparison(string before, string after, string path)
    {
        var tabs = new WorkspaceHeaderTabStrip();
        var old = new WorkspaceHeaderTab("修改前", Icon.Document);
        var next = new WorkspaceHeaderTab("修改后", Icon.Document);
        var content = new ContentControl { Content = Code(after, path) };
        tabs.Add(old); tabs.Add(next); tabs.SelectedTab = next;
        tabs.SelectionChanged += selected => content.Content = Code(selected == old ? before : after, path);
        var subBar = DockChrome.SubTabBar(tabs);
        SetDock(subBar, Dock.Top);
        return new DockPanel { Children = { subBar, content } };
    }

    private static TextCanvas Code(string value, string? path) => new() { Text = value, SyntaxFileName = path, ShowLineNumbers = path != null };

    private static string CleanRead(string value)
    {
        var start = value.IndexOf("<content>", StringComparison.Ordinal);
        var end = value.LastIndexOf("</content>", StringComparison.Ordinal);
        if (start < 0 || end < start + 9) return value;
        return Regex.Replace(value[(start + 9)..end], @"(?m)^[ \t]*\d+: ", "").Trim('\r', '\n');
    }

    private static FuncDataTemplate RowTemplate() => new(x => x is Row, (x, _) => x is Row row ? RenderRow(row) : null);

    private static Control RenderRow(Row row)
    {
        var icon = WorkspaceFileIcon.For(row.Path);
        var kindBrush = row.Kind switch { "write" => "SuccessFgBrush", "edit" => "FgLinkBrush", _ => "FgSecondaryBrush" };
        var label = GitHistoryLayout.Label(KindLabel(row.Kind), kindBrush, 11.5, row.Kind is "write" or "edit");
        var path = GitHistoryLayout.Label(row.Path, "FgPrimaryBrush", 12);
        var status = row.Status switch { "failed" => "失败", "interrupted" => "已中断", "running" => "进行中", _ => "" };
        var time = row.Time is > 0 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(row.Time).ToLocalTime().ToString("g") : "";
        var suffix = GitHistoryLayout.Label(status == "" ? time : status, status == "失败" ? "DangerFgBrush" : "FgSecondaryBrush", 11);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,34,*,Auto"), ColumnSpacing = 4, Height = 27, Margin = new Thickness(6, 0) };
        Control[] items = [icon, label, path, suffix];
        for (var i = 0; i < items.Length; i++) { Grid.SetColumn(items[i], i); grid.Children.Add(items[i]); }
        grid.SizeChanged += (_, _) => suffix.IsVisible = status != "" || grid.Bounds.Width >= 340;
        ToolTip.SetTip(grid, row.Path);
        return grid;
    }

    private static string KindLabel(string kind) => kind switch { "write" => "写入", "edit" => "编辑", "read" => "读取", _ => "全部" };
    private static string? Text(JsonNode? node) => node?.GetValue<string>();

    public void Dispose() { _disposed = true; StopPolling(); }
}
