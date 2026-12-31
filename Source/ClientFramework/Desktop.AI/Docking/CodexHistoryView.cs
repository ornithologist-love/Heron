using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class CodexHistoryView : DockPanel, IDisposable
{
    private sealed record Row(string Thread, string Path, string Title, long Updated, string? Chat = null);
    private readonly AIRuntime _runtime;
    private readonly AIView _conversation;
    private readonly CancellationTokenSource _stop = new();
    private readonly Button _saved = DockChrome.SegmentButton(Tr("codex.saved"), Icon.Chat);
    private readonly Button _available = DockChrome.SegmentButton(Tr("codex.available"), Icon.ArrowDownload);
    private readonly Button _import = DockChrome.ActionButton(Tr("codex.import"), role: "buttonPrimary");
    private readonly CheckBox _all = new() { Content = Tr("codex.all") };
    private readonly TextBox _search = new() { PlaceholderText = Tr("codex.search"), Classes = { "compact" } };
    private readonly TextBlock _count = GitHistoryLayout.Label("", "FgMetaBrush", 12);
    private readonly TextBlock _status = GitHistoryLayout.Label("", "FgMetaBrush", 12);
    private readonly StackPanel _rows = new() { Spacing = 2, Margin = new Thickness(10, 0, 10, 12) };
    private readonly ScrollViewer _scroll = new();
    private readonly HashSet<string> _marked = [];
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, string> _names = new(Paths);
    private readonly Dictionary<CheckBox, Row[]> _checks = [];
    private Row[] _imported = [], _sources = [];
    private bool _choosing, _busy, _loaded;

    public CodexHistoryView(AIRuntime runtime, AIView conversation)
    {
        _runtime = runtime;
        _conversation = conversation;
        var refresh = WorkspaceHeaderTab.Tool(Icon.ArrowClockwise, Tr("tasks.refresh"));
        refresh.Click += async (_, _) => await RefreshAsync(_choosing);
        _available.Click += async (_, _) => await RefreshAsync(true);
        _saved.Click += async (_, _) => await RefreshAsync(false);
        _import.Click += async (_, _) => await ImportAsync();
        _search.TextChanged += (_, _) => RenderRows();
        _all.Click += (_, _) => Toggle(_all);
        var modes = DockChrome.SegmentSwitch(_saved, _available);
        var bar = new DockPanel();
        SetDock(refresh, Dock.Right);
        bar.Children.Add(refresh);
        bar.Children.Add(modes);
        _status.TextWrapping = TextWrapping.Wrap;
        _status.TextTrimming = TextTrimming.None;
        var controls = new DockPanel();
        SetDock(_import, Dock.Right);
        controls.Children.Add(_import);
        controls.Children.Add(_all);
        var header = new StackPanel { Spacing = 8, Margin = new Thickness(12), Children = { bar, _search, controls, _count, _status } };
        SetDock(header, Dock.Top);
        Children.Add(header);
        _scroll.Content = _rows;
        Children.Add(_scroll);
        AttachedToVisualTree += async (_, _) => await RefreshAsync(_choosing);
        runtime.WorkspacesChanged += Changed;
    }

    private void Changed() => Dispatcher.UIThread.Post(async () =>
    {
        if (!_busy && !_choosing && IsEffectivelyVisible) await RefreshAsync(false);
    });

    private async Task RefreshAsync(bool choose)
    {
        if (_busy || _stop.IsCancellationRequested) return;
        _busy = true;
        try
        {
            _status.Text = Tr("codex.loading");
            var data = await _runtime.ReadWorkspaceAsync(_stop.Token);
            _names.Clear();
            foreach (var space in data["workspaces"]!.AsArray().OfType<JsonObject>())
                _names[space["path"]!.ToString()] = space["name"]!.ToString();
            _imported = data["chats"]!.AsArray().OfType<JsonObject>()
                .Where(c => c["codexThread"] != null && c["archived"]?.GetValue<bool>() != true)
                .Select(c => new Row(c["codexThread"]!.ToString(), c["workspace"]!.ToString(), c["title"]!.ToString(),
                    c["updated"]!.GetValue<long>(), c["id"]!.ToString())).ToArray();
            _choosing = choose || !_loaded && _imported.Length == 0;
            _loaded = true;
            if (_choosing)
            {
                var groups = await _runtime.ReadCodexThreadsAsync(_stop.Token);
                var saved = _imported.Select(r => r.Thread).ToHashSet();
                _sources = groups.AsArray().OfType<JsonObject>().SelectMany(g => g["threads"]!.AsArray().OfType<JsonObject>()
                    .Where(t => !saved.Contains(t["id"]!.ToString()))
                    .Select(t => new Row(t["id"]!.ToString(), g["path"]!.ToString(), t["title"]!.ToString(), t["updated"]!.GetValue<long>())))
                    .ToArray();
                _marked.IntersectWith(_sources.Select(r => r.Thread));
            }
            _status.Text = _choosing ? Tr(_sources.Length == 0 ? "codex.empty" : "codex.hint")
                : _imported.Length == 0 ? Tr("codex.noSaved") : "";
        }
        catch (Exception e) { _status.Text = e.Message; }
        finally { _busy = false; RenderRows(); }
    }

    private async Task ImportAsync()
    {
        if (_busy || _marked.Count == 0) return;
        _busy = true;
        _rows.IsEnabled = _all.IsEnabled = _import.IsEnabled = _search.IsEnabled = false;
        var pending = _sources.Where(r => _marked.Contains(r.Thread)).ToArray();
        var processed = 0;
        string? failure = null;
        try
        {
            foreach (var batch in pending.Chunk(8))
            {
                _status.Text = Tr("codex.progress", processed, pending.Length);
                var saved = await _runtime.ImportCodexThreadsAsync(batch.ToDictionary(r => r.Thread, r => r.Path), _stop.Token);
                _marked.ExceptWith(saved.Keys);
                processed += batch.Length;
            }
        }
        catch (Exception e) { failure = e.Message; }
        finally { _busy = false; }
        if (_stop.IsCancellationRequested) return;
        _search.Text = "";
        _scroll.Offset = default;
        var failed = _marked.Count;
        await RefreshAsync(failed != 0);
        if (failure != null) _status.Text = failure;
        else if (failed != 0) _status.Text = Tr("codex.failed", pending.Length - failed, failed);
    }

    private void Toggle(CheckBox box)
    {
        if (!_checks.TryGetValue(box, out var rows)) return;
        foreach (var row in rows)
            if (box.IsChecked == true) _marked.Add(row.Thread); else _marked.Remove(row.Thread);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        foreach (var (box, rows) in _checks)
        {
            var count = rows.Count(r => _marked.Contains(r.Thread));
            box.IsChecked = count == 0 ? false : count == rows.Length ? true : null;
        }
        var picked = _sources.Where(r => _marked.Contains(r.Thread)).ToArray();
        _count.Text = Tr("codex.count", picked.Length, picked.Select(r => r.Path).Distinct(Paths).Count());
        _import.IsEnabled = !_busy && picked.Length > 0;
    }

    private void RenderRows()
    {
        _rows.Children.Clear();
        _checks.Clear();
        _rows.IsEnabled = _search.IsEnabled = !_busy;
        _all.IsVisible = _import.IsVisible = _choosing;
        _saved.Classes.Set("selected", !_choosing);
        _available.Classes.Set("selected", _choosing);
        var query = _search.Text?.Trim() ?? "";
        bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        var shown = (_choosing ? _sources : _imported)
            .Where(r => Match(r.Title) || Match(r.Path) || Match(_names.GetValueOrDefault(r.Path, ""))).ToArray();
        var groups = shown.GroupBy(r => r.Path, Paths).ToArray();
        if (_choosing) _checks[_all] = shown;
        _all.IsEnabled = !_busy && shown.Length > 0;
        if (shown.Length == 0 && query.Length > 0)
            _rows.Children.Add(GitHistoryLayout.Label(Tr("sidebar.noMatches"), "FgMetaBrush", 13));
        foreach (var group in groups)
        {
            var name = _names.GetValueOrDefault(group.Key, Path.GetFileName(group.Key));
            var heading = GitHistoryLayout.Label(name + "  ·  " + group.Count(), "FgPrimaryBrush", 14, true);
            heading.Margin = new Thickness(0, 6, 0, 3);
            _rows.Children.Add(_choosing ? Check(heading, group.ToArray()) : heading);
            var path = GitHistoryLayout.Label(group.Key, "FgMetaBrush", 11);
            ToolTip.SetTip(path, group.Key);
            _rows.Children.Add(path);
            foreach (var row in group)
            {
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
                var title = GitHistoryLayout.Label(row.Title, "FgDefaultBrush", 13);
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                line.Children.Add(title);
                var date = GitHistoryLayout.Label(DateTimeOffset.FromUnixTimeMilliseconds(row.Updated).LocalDateTime.ToString("d"), "FgMetaBrush", 11);
                Grid.SetColumn(date, 1);
                line.Children.Add(date);
                Control control;
                if (_choosing) control = Check(line, [row]);
                else
                {
                    var button = new Button { Content = line, HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 6), Classes = { "ghost" } };
                    button.Click += async (_, _) =>
                    {
                        try { await _conversation.OpenSessionAsync(row.Chat!, _stop.Token); }
                        catch (Exception e) { _status.Text = e.Message; }
                    };
                    control = button;
                }
                ToolTip.SetTip(control, row.Title);
                _rows.Children.Add(control);
            }
        }
        if (_choosing) UpdateSelection();
        else _count.Text = Tr("codex.total", shown.Length, groups.Length);
    }

    private CheckBox Check(Control label, Row[] rows)
    {
        var box = new CheckBox { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _checks.Add(box, rows);
        box.Click += (_, _) => Toggle(box);
        return box;
    }

    public void Dispose()
    {
        _runtime.WorkspacesChanged -= Changed;
        _stop.Cancel();
        _stop.Dispose();
    }
}
