using Avalonia.Platform.Storage;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.Layout;

namespace HeronAI.Facade;

public partial class AISettingsView
{
    protected static StackPanel Bar(params Control[] controls)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var control in controls) bar.Children.Add(control);
        return bar;
    }

    private async Task Authorize(string label, Func<CancellationToken, Task> authorize)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var cancel = new Button { Content = "取消" };
        cancel.Click += (_, _) => stop.Cancel();
        _actions.IsVisible = false;
        _pending.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        _pending.Children.Add(cancel);
        try
        {
            await authorize(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        finally
        {
            _pending.Children.Clear();
            _actions.IsVisible = true;
        }
        await Refresh();
        await _notify();
    }

    private Task Login(string path) => Authorize("等待登录…", async token =>
    {
        var attempt = await _runtime.SettingsAsync(path, token, HttpMethod.Post, new { });
        token.ThrowIfCancellationRequested();
        var url = new Uri(Text(attempt, "url"));
        var reopen = new Button { Content = "重新打开登录页" };
        async Task Open()
        {
            reopen.IsEnabled = false;
            try { await _runtime.OpenExternalUrlAsync(url, "settings", "settings"); }
            catch (Exception) { _error.Text = "无法打开登录页。"; _error.IsVisible = true; }
            finally { reopen.IsEnabled = true; }
        }
        reopen.Click += async (_, _) => await Open();
        _pending.Children.Add(reopen);
        _ = Open();
        var poll = path + "/" + Uri.EscapeDataString(Text(attempt, "id"));
        do { await Task.Delay(3000, token); }
        while (!Flag(await _runtime.SettingsAsync(poll, token, HttpMethod.Post, new { }), "signedIn"));
    });

    private readonly HashSet<string> _expanded = [];

    private async Task ExportPlugin(string package)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage?.CanSave != true) throw new InvalidOperationException("当前环境无法保存文件。");
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出插件 ZIP", SuggestedFileName = package + ".zip", DefaultExtension = "zip",
            ShowOverwritePrompt = true, FileTypeChoices = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }]
        });
        if (file == null) return;
        using (file)
        {
            var path = file.TryGetLocalPath();
            if (path == null || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择本地 .zip 文件。");
            await _runtime.ExportPluginAsync(package, path);
        }
    }

    private static Grid Line(Control label, Control actions)
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        line.Children.Add(label);
        SetColumn(actions, 1);
        line.Children.Add(actions);
        return line;
    }

    private void Connectors(JsonNode data)
    {
        _loginButtons.Clear();
        var plugins = Items(data, "plugins").ToDictionary(p => Text(p, "name"));
        var cards = Items(data, "servers").ToArray();
        var skills = Items(data, "skills").ToArray();
        // A bundled presentation can include MCP services provided by a host content package.
        // Keep that source's skills alongside its services when it belongs to a single suite.
        var owners = cards.SelectMany(card => Items(card, "servers").Select(server =>
                (Source: Text(server, "package"), Owner: Text(card, "package"))))
            .GroupBy(pair => pair.Source)
            .Where(g => Text(plugins.GetValueOrDefault(g.Key), "kind") == "content" &&
                        g.Select(pair => pair.Owner).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Owner);
        string Owner(JsonNode skill) => owners.GetValueOrDefault(Text(skill, "package"), Text(skill, "package"));

        foreach (var key in cards.Select(c => Text(c, "package")).Concat(skills.Select(Owner))
                     .Concat(plugins.Keys.Where(k => Flag(plugins[k], "skills") && !owners.ContainsKey(k))).Distinct())
        {
            var plugin = plugins.GetValueOrDefault(key);
            var groups = cards.Where(c => Text(c, "package") == key).ToArray();
            var title = plugin == null ? "本地技能" : Text(plugin, "title");
            var main = groups.FirstOrDefault(c => Text(c, "title") == title) ?? groups.FirstOrDefault();
            var servers = groups.SelectMany(c => Items(c, "servers")).ToArray();
            var members = skills.Where(s => Owner(s) == key).ToArray();
            var body = new StackPanel { Spacing = 10, Margin = new Avalonia.Thickness(8, 4, 8, 12) };
            var summary = new List<string>();
            Control Identity(string label, JsonNode item)
            {
                var text = NameLabel(label);
                return Text(item, "package") == key ? text : Bar(text, Hint("仅宿主"));
            }
            if (servers.Length > 0)
            {
                summary.Add($"{servers.Length} 个 MCP");
                body.Children.Add(NameLabel("MCP 服务"));
                foreach (var group in groups)
                {
                    var entries = Items(group, "servers").ToArray();
                    foreach (var server in entries)
                    {
                        var source = plugins.GetValueOrDefault(Text(server, "package"));
                        var label = entries.Length == 1 ? Text(group, "title") : Text(server, "name");
                        var identity = Identity(label, server);
                        if (entries.Length == 1 && group != main)
                            identity = Bar(ConnectorMark(Text(group, "icon")), identity);
                        ToolTip.SetTip(identity, Text(server, "name"));
                        body.Children.Add(Connector(identity, server, source, label));
                    }
                }
            }
            if (members.Length > 0)
            {
                summary.Add($"{members.Length} 个技能");
                body.Children.Add(NameLabel("技能"));
                foreach (var skill in members)
                {
                    var description = Hint(Text(skill, "description"));
                    description.MaxLines = 2;
                    description.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
                    ToolTip.SetTip(description, description.Text);
                    body.Children.Add(new StackPanel { Spacing = 2, Children = { Identity(Text(skill, "name"), skill), description } });
                }
            }
            foreach (var id in servers.Concat(members).Select(item => Text(item, "package")).Prepend(key).Distinct())
            {
                if (!plugins.TryGetValue(id, out var source) || Flag(source, "required")) continue;
                var enabled = Flag(source, "enabled");
                var caption = id == key ? "来源 · " + id : "来源 · " + id + "（仅宿主，不随 ZIP 导出）";
                body.Children.Add(Line(Hint(caption), ActionButton(enabled ? "停用" : "启用", () =>
                    Save("plugins/" + Uri.EscapeDataString(id) + (enabled ? "/disable" : "/enable"), HttpMethod.Post, new { }))));
            }
            if (plugin != null && !Flag(plugin, "enabled")) summary.Add("已停用");
            var name = new StackPanel { Children = { NameLabel(title), Hint(string.Join(" · ", summary)) } };
            ToolTip.SetTip(name, Text(main, "zh"));
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            header.Children.Add(ConnectorMark(Text(main, "icon")));
            SetColumn(name, 1);
            header.Children.Add(name);
            var section = new Expander
            {
                Classes = { "flatExpander" }, Header = header, Content = body, IsExpanded = _expanded.Contains(key),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            section.PropertyChanged += (_, e) =>
            {
                if (e.Property != Expander.IsExpandedProperty) return;
                if (section.IsExpanded) _expanded.Add(key); else _expanded.Remove(key);
            };
            if (Text(plugin, "kind") == "agent")
            {
                var export = ActionButton("导出 ZIP", () => ExportPlugin(key));
                export.VerticalAlignment = VerticalAlignment.Top;
                export.Margin = new Avalonia.Thickness(0, 12, 0, 0);
                _rows.Children.Add(Line(section, export));
            }
            else _rows.Children.Add(section);
        }
        _rows.Children.Add(Line(NameLabel("自定义 MCP 服务"), ActionButton("＋ 添加服务", AddServer)));
        foreach (var server in Items(data, "personal"))
            _rows.Children.Add(Connector(Hint(Text(server, "name") + "  " + Text(server, "origin")), server, null));
    }

    private static Control Footer(TextBlock status, bool active, Control actions)
    {
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, MinHeight = 28 };
        var state = Bar(Dot(active), status);
        state.Spacing = 5;
        state.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(state);
        SetColumn(actions, 1);
        footer.Children.Add(actions);
        return footer;
    }

    private CancellationTokenSource? _connection;
    private string? _connecting;
    private readonly Dictionary<string, (Button Button, TextBlock Status, string Original)> _loginButtons = [];

    private void UpdateLoginButtons()
    {
        foreach (var (name, row) in _loginButtons)
        {
            var pending = _connecting == name;
            row.Button.Content = pending ? "取消" : "连接";
            row.Button.IsEnabled = _connection == null || pending;
            row.Status.Text = pending ? "连接中…" : row.Original;
        }
    }

    private async Task ConnectAsync(string name, string title)
    {
        if (_connection != null)
        {
            if (_connecting == name) _connection.Cancel();
            return;
        }
        using var stop = new CancellationTokenSource();
        _connection = stop;
        _connecting = name;
        UpdateLoginButtons();
        _error.IsVisible = false;
        var progress = Hint(title + " · 正在连接…");
        var cancel = SmallButton("取消");
        cancel.Click += (_, _) => stop.Cancel();
        _pending.Children.Clear();
        _pending.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 54, Height = 4,
            VerticalAlignment = VerticalAlignment.Center });
        _pending.Children.Add(progress);
        _pending.Children.Add(cancel);
        void OnProgress(JsonElement message)
        {
            if (!message.TryGetProperty("event", out var kind) || kind.GetString() != "connector-login" ||
                message.GetProperty("name").GetString() != name) return;
            var browser = message.GetProperty("stage").GetString() == "browser";
            Dispatcher.UIThread.Post(() =>
            {
                if (_connection != stop || stop.IsCancellationRequested) return;
                progress.Text = title + (browser ? " · 请在浏览器中完成授权" : " · 正在验证连接…");
                if (_loginButtons.TryGetValue(name, out var row)) row.Status.Text = browser ? "等待授权…" : "验证中…";
            });
        }
        _runtime.EventReceived += OnProgress;
        var connected = false;
        string? failure = null;
        try
        {
            await Task.Yield();
            await _runtime.SettingsAsync("capabilities/login", stop.Token, HttpMethod.Post, new { name });
            stop.Token.ThrowIfCancellationRequested();
            connected = true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            failure = error is InvalidOperationException ? error.Message : "连接失败，请稍后重试。";
        }
        finally
        {
            _runtime.EventReceived -= OnProgress;
            _connection = null;
            _connecting = null;
            _pending.Children.Clear();
            UpdateLoginButtons();
        }
        if (_load == null) return;
        if (failure != null)
        {
            _error.Text = title + " · " + failure;
            _error.IsVisible = true;
            if (_loginButtons.TryGetValue(name, out var row)) row.Status.Text = "连接失败";
            return;
        }
        _pending.Children.Add(Hint(title + (connected ? " · 已连接" : " · 已取消")));
        if (connected)
        {
            if (_loginButtons.TryGetValue(name, out var row) && row.Button.IsEffectivelyVisible)
                await Run(Refresh);
            try { await _notify(); }
            catch (Exception) { /* The next canvas bootstrap reads the saved connector state. */ }
        }
    }

    private Control Connector(Control identity, JsonNode server, JsonNode? plugin, string? title = null)
    {
        var name = Text(server, "name");
        var active = Flag(server, "active");
        var enabled = Flag(server, "enabled");
        var actions = Bar();
        var status = Hint(active ? "已启用" : Flag(server, "needsLogin") ? "待授权" :
            server["enabled"]?.GetValue<bool>() == false || plugin?["enabled"]?.GetValue<bool>() == false ? "已停用" : "未激活");
        if (Flag(server, "oauth") && (active || Flag(server, "needsLogin")))
        {
            var login = SmallButton("连接");
            login.Click += async (_, _) => await ConnectAsync(name, title ?? name);
            _loginButtons[name] = (login, status, status.Text ?? "");
            if (_connection != null) UpdateLoginButtons();
            actions.Children.Add(login);
        }
        var tools = new Border { IsVisible = false };
        if (active)
        {
            var toggle = SmallButton("管理工具 ▾");
            toggle.Click += async (_, _) => await Run(async () =>
            {
                if (tools.Child == null)
                {
                    status.Text = "检查中…";
                    try
                    {
                        var result = await Request("capabilities/mcp", new { name });
                        tools.Child = ToolList(name, result, status);
                    }
                    catch
                    {
                        status.Text = "检查失败";
                        throw;
                    }
                }
                tools.IsVisible = !tools.IsVisible;
                toggle.Content = tools.IsVisible ? "收起工具 ▴" : "管理工具 ▾";
            });
            actions.Children.Add(toggle);
        }
        if (Flag(server, "custom"))
        {
            Task Change(string action) => Save("capabilities/custom/" + action, HttpMethod.Post,
                new { name, url = "", transport = Text(server, "transport"), oauth = Flag(server, "oauth") });
            actions.Children.Add(ActionButton(enabled ? "停用" : "启用", () => Change(enabled ? "disable" : "enable")));
            var remove = new Button { Content = "删除" };
            var cancel = new Button { Content = "取消" };
            var confirm = Bar(cancel, ActionButton("确认删除", () => Change("remove")));
            confirm.IsVisible = false;
            cancel.Click += (_, _) => { confirm.IsVisible = false; remove.IsVisible = true; };
            remove.Click += (_, _) => { confirm.IsVisible = true; remove.IsVisible = false; };
            actions.Children.Add(remove);
            actions.Children.Add(confirm);
        }
        return new StackPanel { Spacing = 6, Children = { Line(identity, Footer(status, active, actions)), tools } };
    }

    private Task AddServer()
    {
        _rows.Children.Clear();
        var name = new TextBox { Width = 300 };
        var url = new TextBox { Width = 300, PlaceholderText = "https://…" };
        var transport = new ComboBox { ItemsSource = new[] { "streamable-http", "sse" }, SelectedIndex = 0 };
        var oauth = new CheckBox { Content = "OAuth" };
        Row("名称", right: name);
        Row("URL", right: url);
        Row("传输方式", right: transport);
        _rows.Children.Add(oauth);
        _rows.Children.Add(Bar(ActionButton("取消", Refresh), ActionButton("添加服务", () =>
            Save("capabilities/custom/add", HttpMethod.Post, new { name = name.Text?.Trim(), url = url.Text?.Trim(),
                transport = transport.SelectedItem, oauth = oauth.IsChecked == true }))));
        return Task.CompletedTask;
    }
}
