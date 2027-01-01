using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Heron.ClientControls.Localization;

namespace HeronAI.Facade;

public partial class AISettingsView
{
    private const string FullAccessPreset = "danger-full-access";
    public Func<Window, string, Task<bool>>? ConfirmDefaultFullAccess { get; init; }

    private void General(JsonNode data)
    {
        const string theme = "ui-theme", chat = "ui-chat";
        MaxWidth = 880;
        _rows.Spacing = 18;
        StackPanel group = null!;
        int rowCount = 0;

        void Group(string title, string description)
        {
            group = new StackPanel();
            rowCount = 0;
            var heading = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold };
            var intro = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8), Children = { heading, Hint(description) } };
            _rows.Children.Add(new StackPanel { Children = { intro, Card(group, new Thickness(16, 3)) } });
        }

        void Setting(string title, Control right, string? detail = null)
        {
            if (rowCount++ != 0)
            {
                var divider = new Border { Height = 1 };
                divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BorderSubtleBrush"));
                group.Children.Add(divider);
            }
            var label = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
            if (detail != null) label.Children.Add(Hint(detail));
            right.VerticalAlignment = VerticalAlignment.Center;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16,
                Margin = new Thickness(0, 9), Children = { label, right } };
            SetColumn(right, 1);
            group.Children.Add(row);
        }

        async Task Store(string ns, string field, JsonNode? value, bool confirmFullAccess = false)
        {
            var updated = data["values"]?[ns]?.DeepClone() ?? new JsonObject();
            if (value == null) updated.AsObject().Remove(field);
            else updated[field] = value;
            var next = await _runtime.SettingsAsync("preferences", Token, HttpMethod.Post,
                new { revision = data["revision"], @namespace = ns, value = updated, confirmFullAccess });
            Token.ThrowIfCancellationRequested();
            // Keep the existing form and focus. Each successful mutation returns the next revision.
            data["revision"] = next["revision"]?.DeepClone();
            data["values"] = next["values"]?.DeepClone();
        }

        Task Change(Func<Task> save) => Run(async () =>
        {
            await save();
            await _notify();
        });

        void Choice(string title, string ns, string field, string fallback, string? detail, params (string Key, string Label)[] choices)
        {
            var current = Text(data["values"]?[ns], field);
            var selected = Array.FindIndex(choices, x => x.Key == current);
            if (selected < 0) selected = Array.FindIndex(choices, x => x.Key == fallback);
            var list = new ComboBox { Width = 180, ItemsSource = choices.Select(x => x.Label).ToArray(), SelectedIndex = selected };
            AutomationProperties.SetName(list, title);
            list.SelectionChanged += async (_, _) =>
            {
                if (list.SelectedIndex < 0 || list.SelectedIndex == selected || _busy) return;
                var index = list.SelectedIndex;
                var key = choices[index].Key;
                await Change(async () =>
                {
                    var token = Token;
                    var full = key == FullAccessPreset;
                    if (full && (TopLevel.GetTopLevel(this) is not Window owner || ConfirmDefaultFullAccess == null ||
                        !await ConfirmDefaultFullAccess(owner, "开启后，新建的兼容本机会话可以直接运行本机命令，主 Agent 修改已授权文件时不再逐次确认。只建议用于你信任的任务；已有会话和定时任务不会被提权。")))
                        return;
                    token.ThrowIfCancellationRequested();
                    await Store(ns, field, JsonValue.Create(key), full);
                    selected = index;
                });
                // Cancellation leaves the previously saved selection in place.
                list.SelectedIndex = selected;
            };
            Setting(title, list, detail);
        }

        void Font(string title, string field, string description)
        {
            var box = new TextBox { Text = Text(data["values"]?[theme], field), Width = 150, PlaceholderText = "默认字体" };
#if DEBUG
            _pendingFontEdits.Add(() => (box.Text?.Trim() ?? "") != Text(data["values"]?[theme], field));
#endif
            AutomationProperties.SetName(box, title);
            var button = SmallButton("应用");
            button.Click += async (_, _) => await Change(() => Store(theme, field,
                string.IsNullOrWhiteSpace(box.Text) ? null : JsonValue.Create(box.Text.Trim())));
            Setting(title, Bar(box, button), description);
        }

        void Size(string title, string field, int max, int fallback)
        {
            var selected = data["values"]?[theme]?[field]?.GetValue<int>() ?? fallback;
            var list = new ComboBox { Width = 180, ItemsSource = Enumerable.Range(10, max - 9).ToArray(), SelectedItem = selected };
            AutomationProperties.SetName(list, title);
            list.SelectionChanged += async (_, _) =>
            {
                if (list.SelectedItem is not int size || size == selected || _busy) return;
                await Change(async () => { await Store(theme, field, JsonValue.Create(size)); selected = size; });
                list.SelectedItem = selected;
            };
            Setting(title, list);
        }

        Group("新会话与权限", "决定新会话能做什么，不会修改已有会话。");
        (string Key, string Label)[] permissions = [("read-only", "仅查看"), ("workspace-write", "工作区内修改")];
        if (ConfirmDefaultFullAccess != null && !Flag(data, "gatewayOnly"))
            permissions = [.. permissions, (FullAccessPreset, "完全权限")];
        Choice("默认权限", "permission", "defaultPreset", "workspace-write",
            "仅查看不修改文件；工作区内修改限制在已授权目录。完全权限允许兼容本机会话运行本机命令，不兼容时以仅查看打开。", permissions);

        var hostName = string.IsNullOrWhiteSpace(HostDisplayName) ? "宿主" : HostDisplayName.Trim();
        Group("语言与外观", $"只影响 AI 界面，不改变{hostName}其他页面。");
        Choice("界面语言", "locale", "preference", "zh", null, ("zh", "中文"), ("en", "English"), ("ja", "日本語"), ("es", "Español"), ("fr", "Français"), ("de", "Deutsch"), ("ru", "Русский"), ("pt", "Português"));
        Choice("主题", theme, "preference", "host", null, ("host", $"跟随{hostName}"),
            ("system", ControlText.Catalog["theme.system"]), ("light", ControlText.Catalog["theme.light"]), ("dark", ControlText.Catalog["theme.dark"]));

        Group("对话行为", "设置消息怎么发送、工具步骤怎么显示。");
        Choice("AI 忙时发送", "ui-conversation", "busyEnter", "queue", "排队会等当前回合结束；引导会尝试把消息加入当前回合。", ("queue", "排队"), ("steer", "引导当前回合"));
        Choice("工具步骤详情", chat, "transcriptView", "detailed", null, ("compact", "精简"), ("standard", "标准"), ("detailed", "详细"), ("verbose", "完整"));
        Choice("折叠工具步骤", chat, "collapseTiming", "completion", null, ("completion", "回答结束后"), ("next-input", "下次发送时"));
        Choice("折叠后保留回复", chat, "foldedReplies", "all", null, ("all", "全部回复"), ("final", "仅最终回复"));
        Choice("链接打开位置", chat, "linkOpening", "sidebar", null, ("sidebar", "侧边栏"), ("new-tab", "新标签页"));
        Choice("用量显示", chat, "performanceUsage", "detailed", null, ("compact", "精简"), ("detailed", "详细"));

        Group("文字显示", UseHostTextFonts ? "中英文正文字体在「通用设置」选择，这里只调整 AI 的字号和等宽字体。" : "调整 AI 正文、代码和终端文字。");
        if (!UseHostTextFonts) Font("正文字体", "textFontFamily", "留空使用默认字体。");
        Size("正文字号", "fontSize", 22, 14);
        Font("代码字体", "codeFontFamily", "影响聊天中的代码。留空使用默认等宽字体。");
        Size("代码字号", "codeFontSize", 16, 11);
        Font("终端字体", "terminalFontFamily", "只影响终端。留空使用默认等宽字体。");
        Size("终端字号", "terminalFontSize", 20, 13);
        var fontGroup = _rows.Children[^1];
        _rows.Children.RemoveAt(_rows.Children.Count - 1);
        _rows.Children.Add(new Expander { Header = "字号与等宽字体", Content = fontGroup, HorizontalAlignment = HorizontalAlignment.Stretch });
    }
}
