using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Avalonia.Controls;
using Avalonia.Layout;

namespace HeronAI.Facade;

public partial class AiSettingsView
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

    private bool _skills;

    private Control ConnectorTabs()
    {
        var buttons = Bar();
        buttons.Spacing = 2;
        var panel = new Border { Child = buttons, CornerRadius = new Avalonia.CornerRadius(9), Padding = new Avalonia.Thickness(3) };
        panel.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgSurfaceBrush"));
        foreach (var skills in new[] { false, true })
        {
            var tab = ActionButton(skills ? "技能" : "连接器", async () =>
            {
                _skills = skills;
                foreach (var entry in buttons.Children.OfType<Button>())
                    if (entry == buttons.Children[_skills ? 1 : 0]) entry.ClearValue(Button.BackgroundProperty);
                    else entry.Background = Avalonia.Media.Brushes.Transparent;
                await Refresh();
            });
            tab.Width = 98;
            tab.HorizontalContentAlignment = HorizontalAlignment.Center;
            if (skills) tab.Background = Avalonia.Media.Brushes.Transparent;
            buttons.Children.Add(tab);
        }
        return panel;
    }

    private void Connectors(JsonNode data)
    {
        _loginButtons.Clear();
        if (_skills)
        {
            foreach (var skill in Items(data, "skills")) Row(Text(skill, "name"), Text(skill, "description"));
            return;
        }
        var plugins = Items(data, "plugins").ToDictionary(p => Text(p, "name"));
        var grid = CardGrid();
        _rows.Children.Add(grid);
        foreach (var group in Items(data, "servers"))
        {
            var servers = Items(group, "servers").ToArray();
            if (servers.Length == 0) continue;
            Control footer;
            if (servers.Length == 1)
            {
                var server = servers[0];
                footer = Connector(server, plugins.GetValueOrDefault(Text(server, "package")), Text(group, "title"));
            }
            else
            {
                var count = servers.Count(s => Flag(s, "active"));
                footer = Footer($"已启用 {count}/{servers.Length} 项", count > 0, ActionButton("配置 ›", () =>
                {
                    _rows.Children.Clear();
                    _rows.Children.Add(Bar(ActionButton("返回", Refresh), ConnectorMark(Text(group, "icon")), NameLabel(Text(group, "title"))));
                    foreach (var server in servers)
                        Row(Text(server, "name"), right: Connector(server, plugins.GetValueOrDefault(Text(server, "package"))));
                    return Task.CompletedTask;
                }));
            }
            grid.Children.Add(ConnectorCard(group, footer));
        }
        var add = ActionButton("＋ 添加服务", AddServer);
        var customHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Avalonia.Thickness(0, 8, 0, 0) };
        customHeader.Children.Add(NameLabel("自定义 MCP 服务"));
        SetColumn(add, 1);
        customHeader.Children.Add(add);
        _rows.Children.Add(customHeader);
        foreach (var server in Items(data, "personal"))
            Row(Text(server, "name"), Text(server, "origin"), Connector(server, null));
    }

    private static Control Footer(string label, bool active, Control actions) => Footer(Hint(label), active, actions);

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
            if (!_skills && _loginButtons.TryGetValue(name, out var row) && row.Button.IsEffectivelyVisible)
                await Run(Refresh);
            try { await _notify(); }
            catch (Exception) { /* The next canvas bootstrap reads the saved connector state. */ }
        }
    }

    private Control Connector(JsonNode server, JsonNode? plugin, string? title = null)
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
        if (active)
            actions.Children.Add(ActionButton("检查", async () =>
            {
                status.Text = "检查中…";
                try
                {
                    var result = await Request("capabilities/mcp", new { name });
                    status.Text = "已验证 · " + Items(result, "tools").Count() + " 个工具";
                    ToolTip.SetTip(status, string.Join("\n", Items(result, "tools")));
                }
                catch (Exception e) when (e is HttpRequestException or InvalidOperationException) { status.Text = "连接异常"; }
            }));
        if (plugin != null && !Flag(plugin, "required"))
        {
            var on = Flag(plugin, "enabled");
            actions.Children.Add(ActionButton("来源", () =>
            {
                _rows.Children.Clear();
                var toggle = new ToggleSwitch { IsChecked = on };
                toggle.IsCheckedChanged += async (_, _) => await Run(() => Save("plugins/" +
                    Uri.EscapeDataString(Text(plugin, "name")) + (on ? "/disable" : "/enable"), HttpMethod.Post, new { }));
                Row(Text(plugin, "title"), Text(plugin, "name"), toggle);
                _rows.Children.Add(ActionButton("返回", Refresh));
                return Task.CompletedTask;
            }));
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
        return Footer(status, active, actions);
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
