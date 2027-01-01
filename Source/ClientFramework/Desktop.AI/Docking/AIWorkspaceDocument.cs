using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using Heron.ClientControls.Files;
using Heron.ClientControls.Tabs;
using Heron.ClientControls.Text;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

internal sealed class AIWorkspaceDocument : DockPanel, IDisposable
{
    private readonly AIRuntime _runtime;
    private readonly string? _session;
    private readonly string _path;
    private readonly string _extension;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ContentControl _body = new();
    private readonly TextBlock _status = GitHistoryLayout.Label("", "FgSecondaryBrush", 12);
    private readonly Border _statusBar;
    private readonly Button _save, _reload, _mode, _previous, _next, _find;
    private readonly Border _markdownModes;
    private readonly Border _modeSeparator = DockChrome.VerticalDivider();
    private readonly Button _rendered = DockChrome.SegmentButton("渲染"), _source = DockChrome.SegmentButton("原文");
    private TextCanvas? _text;
    private RenderAsEdit? _markdown;
    private WorkspaceImagePreview? _image;
    private string _baseline = "";
    private double? _mtime;
    private long _offset, _nextOffset, _size;
    private bool _canWrite, _paged, _busy, _loaded, _disposed, _showSvgSource;
    private int? _line;
    private bool _confirming;
    private readonly Stack<long> _pageHistory = new();

    public AIWorkspaceDocument(AIRuntime runtime, string? session, string path, int? line)
    {
        _runtime = runtime;
        _session = session;
        _path = path;
        _extension = Path.GetExtension(path).ToLowerInvariant();
        _line = line;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        _reload = Tool(Icon.ArrowClockwise, "重新加载文件", () => LoadAsync(confirm: true));
        _save = Tool(Icon.Checkmark, "保存文件", SaveAsync);
        _find = Tool(Icon.Search, "在文件中查找", () => { Find(); return Task.CompletedTask; });
        _mode = Tool(Icon.Code, "切换 SVG 源码和预览", ToggleSvgModeAsync);
        _next = Tool(Icon.ChevronRight, "下一页", () => TurnPageAsync(next: true));
        _previous = Tool(Icon.ChevronLeft, "上一页", () => TurnPageAsync(next: false));
        _markdownModes = DockChrome.SegmentSwitch(_rendered, _source);
        _rendered.Click += (_, _) => SetMarkdownMode(false);
        _source.Click += (_, _) => SetMarkdownMode(true);
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _markdownModes, _modeSeparator, _previous, _next, _mode, _find, _save, _reload },
        };
        var barRow = new DockPanel { Children = { tools, CreateHeading() } };
        SetDock(tools, Dock.Right);
        var bar = DockChrome.Toolbar(barRow, new Thickness(10, 4, 6, 4));
        SetDock(bar, Dock.Top);
        _status.TextWrapping = TextWrapping.Wrap;
        _statusBar = DockChrome.StatusBar(_status);
        _statusBar.IsVisible = false;
        SetDock(_statusBar, Dock.Bottom);
        Children.Add(bar);
        Children.Add(_statusBar);
        Children.Add(_body);
        UpdateButtons();
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, () =>
        {
            if (_disposed) return;
            barRow.Children[1] = CreateHeading();
            UpdateButtons();
        }, typeof(DockChrome));
#endif
        AttachedToVisualTree += (_, _) => { if (!_loaded && !_busy && !_disposed) _ = LoadAsync(); };
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.S || e.KeyModifiers != (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) return;
            e.Handled = true;
            await SaveAsync();
        }, RoutingStrategies.Tunnel);
    }

    private Control CreateHeading()
    {
        var icon = DockChrome.Glyph(DockChrome.FileIcon(_path), 16);
        var label = GitHistoryLayout.Label(Path.GetFileName(_path), "FgPrimaryBrush", 12.5, true);
        var heading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, label },
        };
        ToolTip.SetTip(heading, _path);
        return heading;
    }

#if DEBUG
    internal bool CanReloadForDevelopment => !_busy && !_confirming && _markdown?.HasPendingEdit != true && !Dirty;
#endif

    private void SetMarkdownMode(bool source)
    {
        if (_markdown is not { } md || md.ShowSource == source) return;
        md.CommitPendingEdit();
        md.ShowSource = source;
        UpdateButtons();
    }

    private void Find()
    {
        if (_markdown is { } md) md.OpenFind();
        else _text?.OpenFind();
    }

    private Button Tool(Icon icon, string title, Func<Task> action)
    {
        var button = WorkspaceHeaderTab.Tool(icon, title);
        button.Click += async (_, _) => await action();
        return button;
    }

    private static bool IsImage(string extension) => extension is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico" or ".svg";
    private string Buffer => _markdown?.Text ?? _text?.Text ?? "";
    private bool Dirty => _mtime.HasValue && !string.Equals(Buffer, _baseline, StringComparison.Ordinal);

    public async Task<bool> ConfirmCloseAsync()
    {
        _markdown?.CommitPendingEdit();
        if (_busy && Dirty) return false;
        return !Dirty || await ConfirmDiscardAsync("关闭文件");
    }

    private async Task<bool> ConfirmDiscardAsync(string title)
    {
        if (_confirming || TopLevel.GetTopLevel(this) is not Window owner) return false;
        var cancel = DockChrome.ActionButton("取消", role: "buttonSecondary");
        cancel.IsCancel = true;
        var discard = DockChrome.ActionButton("放弃修改", role: "buttonDanger");
        var message = new TextBlock { Text = "此文件还有未保存的修改。", TextWrapping = TextWrapping.Wrap };
        message.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
        var dialog = DockChrome.Dialog(title, new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                message,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, discard },
                },
            },
        }, 340);
        cancel.Click += (_, _) => dialog.Close(false);
        discard.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        _confirming = true;
        try { return await dialog.ShowDialog<bool>(owner); }
        finally { _confirming = false; }
    }

    public void RevealLine(int? line)
    {
        if (line is not > 0) return;
        _line = line;
        Dispatcher.UIThread.Post(ApplyLine, DispatcherPriority.Loaded);
    }

    private void ApplyLine()
    {
        if (_disposed || _line is not > 0 || _paged) return;
        var line = _line.Value;
        if (_markdown != null) _markdown.RevealLine(line);
        else if (_text?.Document is { } doc && _mtime.HasValue)
        {
            line = Math.Clamp(line, 1, doc.LineCount);
            _text.CaretOffset = doc.GetLineByNumber(line).Offset;
            _text.ScrollTo(line, 1);
        }
        else return;
        _line = null;
    }

    private async Task LoadAsync(bool confirm = false)
    {
        if (_busy || _disposed) return;
        _markdown?.CommitPendingEdit();
        if (confirm && Dirty && !await ConfirmDiscardAsync("重新加载文件")) return;
        if (_busy || _disposed) return;
        _loaded = true;
        if (string.IsNullOrWhiteSpace(_session)) { Status("没有可用于访问此文件的会话。"); return; }
        _busy = true;
        Status("正在打开文件…");
        UpdateButtons();
        var token = _lifetime.Token;
        try
        {
            var scope = await _runtime.DockFileAsync("session.cwd", new { sessionId = _session }, token);
            _canWrite = scope["canWrite"]?.GetValue<bool>() == true;
            if (_text != null) _text.IsReadOnly = !_canWrite || !_mtime.HasValue;
            if (_markdown != null) _markdown.IsReadOnly = !_canWrite;
            if (IsImage(_extension) && !_showSvgSource)
            {
                var bytes = await _runtime.DockImageAsync(_session, _path, token);
                token.ThrowIfCancellationRequested();
                WorkspaceImagePreview preview;
                try { preview = new WorkspaceImagePreview(_path, bytes); }
                catch (Exception error) when (_extension == ".svg" && IsFileError(error))
                {
                    await LoadTextAsync(token);
                    _showSvgSource = true;
                    Status("此 SVG 不能原生渲染，已打开源码。");
                    return;
                }
                var frame = new Border { Padding = new Thickness(16), Child = preview };
                frame.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgContentBrush"));
                ReplaceBody(frame);
                _image = preview;
                Status($"图片预览 · {bytes.Length:N0} 字节");
            }
            else await LoadTextAsync(token);
            Dispatcher.UIThread.Post(ApplyLine, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error)) { Status("打开失败：" + error.Message); }
        finally { _busy = false; UpdateButtons(); }
    }

    private async Task LoadTextAsync(CancellationToken token)
    {
        var file = await _runtime.DockFileAsync("fs.read", new { sessionId = _session, path = _path }, token);
        token.ThrowIfCancellationRequested();
        var size = file["size"]?.GetValue<long>() ?? 0;
        var kind = file["kind"]?.GetValue<string>();
        if (kind == "text")
        {
            var value = file["content"]?.GetValue<string>() ?? "";
            var isMarkdown = _extension is ".md" or ".markdown" or ".mdown" or ".mkd" or ".mkdn";
            if (isMarkdown && value.Length <= 512 * 1024)
            {
                var markdown = new RenderAsEdit { Text = value, IsReadOnly = !_canWrite, ShowYamlFrontMatter = true, Compact = true,
                    ShowSource = _markdown?.ShowSource ?? false };
                ReplaceBody(markdown);
                _markdown = markdown;
                AutomationProperties.SetName(markdown, "Markdown：" + Path.GetFileName(_path));
                markdown.StateChanged += Edited;
                markdown.FindRequested += Find;
            }
            else ShowText(value, !_canWrite, _path);
            _baseline = value;
            _mtime = file["mtimeMs"]?.GetValue<double>();
            Status(isMarkdown && _markdown == null ? (_canWrite ? "Markdown 过大，仅提供原文编辑。" : "Markdown 过大，仅提供原文查看。") : _canWrite ? "" : "只读");
        }
        else if (kind == "too-large")
        {
            var page = await ReadPageAsync(0, token);
            token.ThrowIfCancellationRequested();
            _pageHistory.Clear();
            ShowPage(page, 0);
        }
        else
        {
            var bytes = Convert.FromBase64String(file["head"]?.GetValue<string>() ?? "");
            ShowText(Hex(bytes), true, null);
            Status($"二进制文件 · {size:N0} 字节 · 仅显示前 {bytes.Length:N0} 字节");
        }
    }

    private Task<JsonNode> ReadPageAsync(long offset, CancellationToken token) =>
        _runtime.DockFileAsync("fs.readPage", new { sessionId = _session, path = _path, offset }, token);

    private void ShowPage(JsonNode page, long offset)
    {
        ShowText(page["text"]?.GetValue<string>() ?? "", true, _path);
        _paged = true;
        _offset = offset;
        _nextOffset = page["nextOffset"]?.GetValue<long>() ?? offset;
        _size = page["size"]?.GetValue<long>() ?? 0;
        Status($"大文件 · 只读 · 字节 {offset:N0}–{_nextOffset:N0} / {_size:N0}");
    }

    private async Task TurnPageAsync(bool next)
    {
        if (_busy || !_paged || _disposed) return;
        var offset = next ? _nextOffset : _pageHistory.Peek();
        var old = _offset;
        _busy = true;
        UpdateButtons();
        var token = _lifetime.Token;
        try
        {
            var page = await ReadPageAsync(offset, token);
            token.ThrowIfCancellationRequested();
            if (next) _pageHistory.Push(old); else _pageHistory.Pop();
            ShowPage(page, offset);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error)) { Status("无法读取此页：" + error.Message); }
        finally { _busy = false; UpdateButtons(); }
    }

    private async Task ToggleSvgModeAsync()
    {
        if (_extension != ".svg") return;
        var original = _showSvgSource;
        _showSvgSource = !original;
        await LoadAsync(confirm: true);
        _showSvgSource = _image == null;
    }

    private async Task SaveAsync()
    {
        if (_disposed || _busy || !_canWrite || !_mtime.HasValue) return;
        _markdown?.CommitPendingEdit();
        if (!Dirty) return;
        _busy = true;
        UpdateButtons();
        var value = Buffer;
        var token = _lifetime.Token;
        try
        {
            var result = await _runtime.DockFileAsync("fs.write", new { sessionId = _session, path = _path,
                content = value, expectedMtimeMs = _mtime.Value }, token);
            token.ThrowIfCancellationRequested();
            _mtime = result["mtimeMs"]?.GetValue<double>();
            _baseline = value;
            Status(Dirty ? "有未保存的修改" : "已保存");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsFileError(error))
        {
            Status(error.Message == "fs-conflict" ? "文件已在外部修改，未覆盖磁盘内容。当前编辑仍保留。" : "保存失败：" + error.Message);
        }
        finally { _busy = false; UpdateButtons(); }
    }

    private void ShowText(string value, bool readOnly, string? syntax)
    {
        var text = new TextCanvas { Text = value, IsReadOnly = readOnly, SyntaxFileName = syntax, ShowLineNumbers = syntax != null };
        AutomationProperties.SetName(text, "文件文本：" + Path.GetFileName(_path));
        ReplaceBody(text);
        _text = text;
        text.TextChanged += (_, _) => Edited();
        if (readOnly) return;
        var paste = new MenuItem { Header = "粘贴" };
        paste.Click += (_, _) => text.Paste();
        text.ContextMenu?.Items.Add(paste);
    }

    private void ReplaceBody(Control control)
    {
        _body.Content = control;
        _image?.Dispose();
        _image = null;
        _markdown = null;
        _text = null;
        _mtime = null;
        _paged = false;
    }

    private void Edited() { if (!_disposed) { Status(Dirty ? "有未保存的修改" : ""); UpdateButtons(); } }
    private void Status(string text) { _status.Text = text; _statusBar.IsVisible = text.Length > 0; }
    private void UpdateButtons()
    {
        if (_disposed) return;
        _reload.IsEnabled = !_busy;
        _save.IsVisible = _canWrite && _mtime.HasValue;
        _save.IsEnabled = !_busy && Dirty;
        _markdownModes.IsVisible = _modeSeparator.IsVisible = _markdown != null;
        SetSelected(_rendered, _markdown?.ShowSource == false);
        SetSelected(_source, _markdown?.ShowSource == true);
        _find.IsVisible = _text != null || _markdown != null;
        _mode.IsVisible = _extension == ".svg" && (_image != null || _mtime.HasValue);
        _mode.IsEnabled = !_busy;
        _next.IsVisible = _previous.IsVisible = _paged;
        _next.IsEnabled = !_busy && _nextOffset > _offset && _nextOffset < _size;
        _previous.IsEnabled = !_busy && _pageHistory.Count > 0;
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.Classes.Set("selected", selected);
        AutomationProperties.SetName(button, (string)button.Content! + (selected ? "（当前）" : ""));
    }

    private static string Hex(byte[] bytes)
    {
        var output = new StringBuilder();
        for (var i = 0; i < bytes.Length; i += 16)
        {
            var chunk = bytes.AsSpan(i, Math.Min(16, bytes.Length - i));
            output.Append($"{i:X8}  ");
            foreach (var value in chunk) output.Append($"{value:X2} ");
            output.Append(' ', (16 - chunk.Length) * 3 + 1);
            foreach (var value in chunk) output.Append(value is >= 32 and <= 126 ? (char)value : '.');
            output.AppendLine();
        }
        return output.ToString();
    }

    private static bool IsFileError(Exception error) => error is HttpRequestException or IOException or InvalidOperationException or
        ArgumentException or UnauthorizedAccessException or OperationCanceledException or FormatException;

    public void Dispose()
    {
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _image?.Dispose();
    }
}
