using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
#if DEBUG
using Avalonia.VisualTree;
#endif

namespace HeronAI.Facade;

public sealed partial class AIRuntime
{
    private static readonly HttpClient SettingsClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromMinutes(4) };

    internal async Task<JsonNode> SettingsAsync(string route, CancellationToken token, HttpMethod? method = null, object? body = null)
    {
        var ready = await StartAsync(token);
        var origin = $"http://127.0.0.1:{ready.Port}";
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"{origin}/api/{route}");
        var auth = System.Web.HttpUtility.ParseQueryString(ready.Query)["auth"];
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
        request.Headers.Add("Origin", origin);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await SettingsClient.SendAsync(request, token);
        if (!response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var failure = await response.Content.ReadFromJsonAsync<JsonNode>(token);
            if (failure?["error"]?.GetValue<string>() is { Length: > 0 } message)
                throw new InvalidOperationException(message);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new InvalidOperationException("设置已更新，请刷新后重试。");
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return new JsonObject();
        return await response.Content.ReadFromJsonAsync<JsonNode>(token) ?? new JsonObject();
    }
}

public partial class AISettingsView : Grid
#if DEBUG
    , Heron.ClientControls.IViewHotReloadGuard
#endif
{
    public bool UseHostTextFonts { get; init; }
    /// <summary>Host product name used in appearance copy. Empty falls back to a generic host label.</summary>
    public string HostDisplayName { get; init; } = "";
    private readonly AIRuntime _runtime;
    private readonly string _id;
    private readonly Func<string, Task> _openSession;
    protected readonly Func<Task> _notify;
    protected readonly StackPanel _rows = new() { Spacing = 10, Margin = new Thickness(0, 0, 12, 8) };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
    private Button? _retry;
    private CancellationTokenSource? _load;
    protected readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
    private readonly StackPanel _pending = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    protected bool _busy;

    private readonly Func<Button>? _createRefreshButton;

    public AISettingsView(AIRuntime runtime, string id, Func<string, Task> openSession, Func<Task> notify)
        : this(runtime, id, openSession, notify, null) { }

    public AISettingsView(AIRuntime runtime, string id, Func<string, Task> openSession, Func<Task> notify,
        Func<Button>? createRefreshButton)
    {
        _runtime = runtime;
        _id = id;
        _openSession = openSession;
        _notify = notify;
        _createRefreshButton = createRefreshButton;
#if DEBUG
        Heron.ClientControls.ViewHotReload.ObserveWhenIdle(this, RefreshForDevelopment, typeof(AISettingsView));
#endif
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
        if (id == "agent-presets")
        {
            Children.Add(_rows);
            RenderPresets();
            return;
        }
        _actions.HorizontalAlignment = HorizontalAlignment.Right;
        if (id != "general") _actions.Children.Add(RefreshButton(Refresh));
        Children.Add(_actions);
        _error.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("DangerFgBrush"));
        var feedback = new StackPanel { Spacing = 6, Children = { _error } };
        if (id == "general")
        {
            _retry = ActionButton("重新加载", Refresh);
            _retry.IsVisible = false;
            feedback.Children.Add(_retry);
        }
        if (id == "plugins") feedback.Children.Add(_pending);
        else Children.Add(_pending);
        SetRow(feedback, 1);
        Children.Add(feedback);
        SetRow(_rows, 2);
        Children.Add(_rows);
        EffectiveViewportChanged += (_, _) =>
        {
            if (IsEffectivelyVisible && _load == null) _ = Run(Refresh);
        };
        AttachedToVisualTree += (_, _) => { if (IsEffectivelyVisible && _load == null) _ = Run(Refresh); };
        DetachedFromVisualTree += (_, _) => { _connection?.Cancel(); _load?.Cancel(); _load?.Dispose(); _load = null; _rows.Children.Clear(); };
    }

    private void RenderPresets()
    {
        Row("单体模式", "由当前 Agent 独立完成任务。");
        Row("编排模式", "允许当前 Agent 委派子任务、并行执行和交接。");
    }

#if DEBUG
    private readonly List<Func<bool>> _pendingFontEdits = [];

    bool Heron.ClientControls.IViewHotReloadGuard.CanRefreshView =>
        !_busy && _connection == null && _pending.Children.Count == 0 && _actions.IsVisible &&
        !_pendingFontEdits.Any(changed => changed()) && !_rows.GetVisualDescendants().OfType<TextBox>().Any(box =>
            box.IsKeyboardFocusWithin || box.PasswordChar != '\0' && !string.IsNullOrEmpty(box.Text) ||
            _id is "plugins" or "models" && box.GetVisualAncestors().OfType<Control>()
                .TakeWhile(parent => parent != _rows).All(parent => parent.IsVisible) && box.IsVisible);

    private void RefreshForDevelopment()
    {
        if (_id == "agent-presets")
        {
            _rows.Children.Clear();
            RenderPresets();
        }
        else if (_load != null) _ = Run(Refresh);
    }
#endif

    protected async Task Run(Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        _actions.IsEnabled = _rows.IsEnabled = false;
        _error.Text = null;
        _error.IsVisible = false;
        if (_retry != null) _retry.IsVisible = false;
        try { await work(); }
        catch (OperationCanceledException) when (_load == null) { }
        catch (Exception e) { _error.Text = e is InvalidOperationException ? e.Message : "无法完成操作，请刷新后重试。"; }
        finally
        {
            _error.IsVisible = !string.IsNullOrEmpty(_error.Text);
            if (_retry != null) _retry.IsVisible = _error.IsVisible;
            _actions.IsEnabled = _rows.IsEnabled = true;
            _busy = false;
        }
    }

    public Control? TakeHeaderActions()
    {
        if (_actions.Children.Count == 0 || !Children.Remove(_actions)) return null;
        _actions.Margin = default;
        return _actions;
    }

    protected Button RefreshButton(Func<Task> action)
    {
        var button = _createRefreshButton?.Invoke() ?? SmallButton("刷新");
        button.Click += async (_, _) => await Run(action);
        return button;
    }

    protected Button ActionButton(string label, Func<Task> action)
    {
        var button = SmallButton(label);
        button.Click += async (_, _) => await Run(action);
        return button;
    }

    private static Button SmallButton(string label)
    {
        var button = new Button { Content = label, VerticalAlignment = VerticalAlignment.Center };
        button.Classes.Add("contentButton");
        button.Classes.Add("buttonSmall");
        button.Classes.Add("buttonSecondary");
        button.MinWidth = 0;
        button.MinHeight = 28;
        button.Padding = new Thickness(9, 4);
        return button;
    }

    protected void Row(string title, string? detail = null, Control? right = null, Control? icon = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(icon == null ? NameLabel(title) : Bar(icon, NameLabel(title)));
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var hint = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            hint.Classes.Add("textSecondary");
            labels.Children.Add(hint);
        }
        grid.Children.Add(labels);
        if (right != null) { SetColumn(right, 1); grid.Children.Add(right); }
        _rows.Children.Add(Card(grid, new Thickness(16, 12)));
    }

    protected CancellationToken Token => _load?.Token ?? new CancellationToken(true);
    protected static string Text(JsonNode? row, string key) => row?[key]?.ToString() ?? "";
    protected static bool Flag(JsonNode? row, string key) => row?[key]?.GetValue<bool>() == true;
    protected static IEnumerable<JsonNode> Items(JsonNode? row, string key) =>
        row?[key] is JsonArray items ? items.OfType<JsonNode>() : [];

    protected async Task Save(string path, HttpMethod method, object? body)
    {
        var token = Token;
        await _runtime.SettingsAsync(path, token, method, body);
        token.ThrowIfCancellationRequested();
        await Refresh();
        await _notify();
    }

    protected Task<JsonNode> Request(string route, object? body = null) =>
        _runtime.SettingsAsync(route, Token, body == null ? HttpMethod.Get : HttpMethod.Post, body);

    protected virtual async Task LoadSection(CancellationToken token)
    {
        var route = _id switch { "general" => "preferences", "plugins" => "capabilities", _ => "bootstrap" };
        var data = await Request(route);
        token.ThrowIfCancellationRequested();
        switch (_id)
        {
            case "general": General(data); break;
            case "models": Models(data); break;
            case "plugins": Connectors(data); break;
            case "archived-sessions": Archived(data); break;
            case "agent-tools": await Agents(data, token); break;
        }
    }

    protected async Task Refresh()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = new CancellationTokenSource();
        _rows.Children.Clear();
#if DEBUG
        _pendingFontEdits.Clear();
#endif
        await LoadSection(Token);
    }

    private void Models(JsonNode data)
    {
        MaxWidth = 720;
        _rows.Spacing = 8;
        _rows.Children.Add(Hint("填入各提供商的 API 密钥即可使用其模型。"));
        var channels = Items(data, "channels").ToArray();
        var models = Items(data, "models").Where(m => m["externalProtocol"] == null && !Flag(m, "gateway")).ToArray();
        var providers = models.Concat(channels.Where(c => !models.Any(m => Text(m, "provider") == Text(c, "provider"))))
            .GroupBy(m => Text(m, "provider")).OrderByDescending(g => Flag(g.First(), "hosted"));
        foreach (var group in providers)
        {
            var first = group.First();
            var title = Text(first, "providerName");
            var body = new StackPanel { Spacing = 12 };
            var identity = Bar();
            identity.Spacing = 6;
            if (Mark(group.Key) is { } icon) identity.Children.Add(icon);
            identity.Children.Add(NameLabel(title));
            if (Flag(first, "signedIn") || Flag(first, "hasKey"))
                identity.Children.Add(Dot(true));
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(identity);
            body.Children.Add(header);
            _rows.Children.Add(Card(body, new Thickness(14, 12)));
            if (Flag(first, "hosted"))
            {
                var offer = Hint(first["notice"]?.ToString() ?? Text(first, "offer"));
                if (first["notice"] == null) offer.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextSuccessBrush"));
                body.Children.Add(offer);
                continue;
            }
            if (Flag(data, "gatewayOnly") || group.Select(m => (Text(m, "endpoint"), Text(m, "api"))).Distinct().Count() != 1)
            {
                if (!Flag(data, "gatewayOnly"))
                    foreach (var entry in group.Where(m => m["id"] != null))
                        ProviderEditor(body, entry);
                continue;
            }
            var discover = channels.Any(c => Text(c, "provider") == group.Key && Text(c, "endpoint") == Text(first, "endpoint"));
            var route = discover ? "channels/" + Uri.EscapeDataString(group.Key) : "models/" + Uri.EscapeDataString(Text(first, "id"));
            var field = new TextBox { PasswordChar = '●', PlaceholderText = "API Key", Width = 155 };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            buttons.Children.Add(field);
            buttons.Children.Add(ActionButton("更新 API Key", async () =>
            {
                if (string.IsNullOrWhiteSpace(field.Text)) throw new InvalidOperationException("请填写 API Key。");
                var key = field.Text;
                field.Text = null;
                await Save(route + "/credential", HttpMethod.Put, new { key });
            }));
            if (Flag(first, "hasKey") && Text(first, "id").Length != 0)
            {
                var confirmation = Bar(ActionButton("取消", Refresh), ActionButton("确认清除", () =>
                    Save("models/" + Uri.EscapeDataString(Text(first, "id")) + "/credential", HttpMethod.Delete, null)));
                confirmation.IsVisible = false;
                buttons.Children.Add(ActionButton("清除 API Key", () => { confirmation.IsVisible = true; buttons.IsVisible = false; return Task.CompletedTask; }));
                body.Children.Add(confirmation);
            }
            buttons.IsVisible = false;
            var edit = ActionButton(discover && !Flag(first, "hasKey") ? "更新 API Key" : "编辑", () =>
            {
                buttons.IsVisible = !buttons.IsVisible;
                if (buttons.IsVisible) field.Focus();
                else field.Text = null;
                return Task.CompletedTask;
            });
            SetColumn(edit, 1);
            header.Children.Add(edit);
            body.Children.Add(buttons);
            foreach (var custom in group.Where(m => Flag(m, "custom"))) ProviderEditor(body, custom);
            if (Text(first, "loginLabel") is { Length: > 0 } label)
            {
                var path = "models/" + Uri.EscapeDataString(Text(first, "id")) + "/login";
                var clear = ActionButton("清除 " + label, () => Save(path, HttpMethod.Delete, null));
                clear.IsEnabled = Flag(first, "signedIn");
                body.Children.Add(Bar(ActionButton(label, () => Login(path)), clear));
            }
            if (Uri.TryCreate(Text(first, "helpUrl"), UriKind.Absolute, out var help) && help.Scheme == "https")
            {
                var link = new Button { Content = title + " API Keys", Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0), Padding = new Thickness(0), MinHeight = 0, MinWidth = 0, FontSize = 13 };
                link.Bind(Button.ForegroundProperty, new DynamicResourceExtension("AccentBrush"));
                link.Click += async (_, _) => await Run(() => _runtime.OpenExternalUrlAsync(help, "settings", "settings"));
                var helpRow = Bar(Hint("没有 Token？前往"), link, Hint("获取。"));
                helpRow.Spacing = 4;
                body.Children.Add(helpRow);
            }
        }
        if (!Flag(data, "gatewayOnly")) ProviderEditor(_rows, null);
    }

    private void Archived(JsonNode data)
    {
        foreach (var chat in Items(data, "chats").Where(c => Flag(c, "archived")).OrderByDescending(c => c["updated"]?.GetValue<long>()))
        {
            var id = Uri.EscapeDataString(Text(chat, "id"));
            var delete = ActionButton("删除本地会话", () => ConfirmRemoval(chat));
            delete.IsVisible = ConfirmArchivedSessionDeletion != null;
            Row(Text(chat, "title"), Text(chat, "workspace"), Bar(
                ActionButton("恢复", () => Save("chats/" + id, HttpMethod.Patch, new { archived = false })),
                delete));
        }
        if (_rows.Children.Count == 0) Row("暂无已归档的会话");
    }

    // The product may own a configuration card even before that provider has any model rows.
    protected virtual string? ConfigurableAgentProvider(JsonNode catalog) => null;
    protected virtual Task AddAgentProviderCardAsync(JsonNode catalog, JsonNode? workspace, CancellationToken token) => Task.CompletedTask;

    protected async Task NewAgentSessionAsync(string workspace, string model)
    {
        var chat = await Request("chats", new { workspace, model, useDefaultPermission = true });
        _runtime.NotifySessionsChanged();
        await _openSession(Text(chat, "id"));
    }

    private async Task Agents(JsonNode data, CancellationToken token)
    {
        var configurable = ConfigurableAgentProvider(data);
        var agents = Items(data, "models").Where(m => m["externalProtocol"] != null && Text(m, "provider") != configurable).ToArray();
        var quota = await _runtime.ReadQuotaAsync(token, fast: true);
        token.ThrowIfCancellationRequested();
        var spaces = Items(data, "workspaces").ToArray();
        var picker = new ComboBox { ItemsSource = spaces.Select(s => Text(s, "name")).ToArray(), MinWidth = 160,
            SelectedIndex = Math.Max(0, Array.FindIndex(spaces, s => Text(s, "id") == _agentWorkspace)) };
        if (agents.Length > 0 || configurable != null) Row("工作区", right: picker);
        picker.SelectionChanged += async (_, _) =>
        {
            if (picker.SelectedIndex < 0 || _busy) return;
            _agentWorkspace = Text(spaces[picker.SelectedIndex], "id");
            await Run(Refresh);
        };
        var target = spaces.ElementAtOrDefault(picker.SelectedIndex);
        foreach (var group in agents.GroupBy(m => Text(m, "provider") is "codex" or "cursor" or "agy" ? Text(m, "provider") : Text(m, "model")))
        {
            var first = group.First();
            var info = quota.Providers?.FirstOrDefault(p => p.Id == group.Key);
            var summary = string.Join(" · ", (info?.Metrics ?? []).Where(m => m.Percent != null).Select(m => $"{m.Label} {m.Percent:0}%"));
            if (info?.AgyUpdated is { } updated) summary += "\n" + updated;
            var tools = Bar(RefreshButton(async () =>
            {
                await _runtime.ReadQuotaAsync(Token, refresh: true, provider: group.Key);
                await Refresh();
            }));
            if (target != null)
            {
                var ids = group.Select(m => Text(m, "id")).ToHashSet();
                var recent = Items(data, "chats").Where(c => !Flag(c, "archived") && ids.Contains(Text(c, "model"))
                    && Text(c, "workspace") == Text(target, "path")).MaxBy(c => c["updated"]?.GetValue<long>());
                if (recent != null) tools.Children.Add(ActionButton("继续最近会话", () => _openSession(Text(recent, "id"))));
                tools.Children.Add(ActionButton("新建会话", () => NewAgentSessionAsync(Text(target, "id"), Text(first, "id"))));
            }
            Row(Text(first, "providerName"), Text(first, "modelName") + (summary.Length > 0 ? "\n" + summary : ""), tools, Mark(group.Key));
        }
        var pending = data["pendingLocalModels"]?.GetValue<int>() ?? 0;
        if (configurable != null) await AddAgentProviderCardAsync(data, target, token);
        if (agents.Length == 0 && configurable == null) Row(pending > 0 ? "正在检测本机 Agent…" : "未检测到本机 Agent");
        if (pending > 0) _ = WatchAgents(pending, token);
    }

    private async Task WatchAgents(int pending, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token);
                if ((await _runtime.SettingsAsync("models/pending", token)).GetValue<int>() == pending || _busy || _rows.IsKeyboardFocusWithin) continue;
                await Run(Refresh);
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
    }
}
