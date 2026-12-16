using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;

namespace HeronAI.Facade;

public partial class AiSettingsView
{
    private string? _agentWorkspace;

    public Func<Window, string, Task<bool>>? ConfirmArchivedSessionDeletion { get; init; }

    private async Task ConfirmRemoval(JsonNode chat)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || ConfirmArchivedSessionDeletion is not { } confirm)
            return;

        var token = Token;
        var message = $"删除“{Text(chat, "title")}”的本地会话记录？此操作无法撤销。原 DSH 历史和运行检查点会保留。";
        if (await confirm(owner, message) && !token.IsCancellationRequested && TopLevel.GetTopLevel(this) == owner)
            await Save("chats/" + Uri.EscapeDataString(Text(chat, "id")), HttpMethod.Delete, null);
    }

    private void ProviderEditor(StackPanel parent, JsonNode? entry)
    {
        var panel = new StackPanel { Spacing = 8 };
        var container = Card(panel, new Thickness(14));
        container.IsVisible = false;
        var provider = new TextBox { PlaceholderText = "提供商 ID", Text = Text(entry, "provider") };
        var endpoint = new TextBox { PlaceholderText = "Base URL", Text = Text(entry, "endpoint") };
        var key = new TextBox { PlaceholderText = "API Key", PasswordChar = '●' };
        var api = new ComboBox { ItemsSource = new[] { "openai-completions", "openai-responses" },
            SelectedIndex = Text(entry, "api") == "openai-responses" ? 1 : 0 };
        var model = new TextBox { PlaceholderText = "模型 ID", Text = Text(entry, "model") };
        var window = new TextBox { PlaceholderText = "上下文窗口", Text = entry?["window"]?.ToString() ?? "1000000" };
        var output = new TextBox { PlaceholderText = "最大输出 Token（可选）", Text = Text(entry, "output") };
        var choices = new ComboBox { IsVisible = false };
        choices.SelectionChanged += (_, _) => { if (choices.SelectedItem is string id) model.Text = id; };
        var discover = ActionButton("获取模型列表", async () =>
        {
            var rows = await Request("models/discover", new { endpoint = endpoint.Text?.Trim(), key = key.Text });
            choices.ItemsSource = rows.AsArray().Select(x => Text(x, "id")).ToArray();
            choices.IsVisible = true;
        });
        var save = ActionButton("保存", async () =>
        {
            if (!int.TryParse(window.Text, out var size)) throw new InvalidOperationException("请输入有效的上下文窗口。");
            int? max = null;
            if (!string.IsNullOrWhiteSpace(output.Text))
                max = int.TryParse(output.Text, out var count) ? count : throw new InvalidOperationException("请输入有效的最大输出 Token。");
            await Save("models", HttpMethod.Post, new { provider = provider.Text?.Trim(), endpoint = endpoint.Text?.Trim(),
                api = api.SelectedItem, model = model.Text?.Trim(), window = size, output = max, key = key.Text });
            key.Text = null;
        });
        panel.Children.Add(provider);
        panel.Children.Add(endpoint);
        panel.Children.Add(key);
        panel.Children.Add(Bar(api, discover));
        panel.Children.Add(choices);
        panel.Children.Add(model);
        panel.Children.Add(window);
        panel.Children.Add(output);
        panel.Children.Add(Bar(ActionButton("取消", Refresh), save));
        parent.Children.Add(ActionButton(entry == null ? "添加模型提供商" : "配置 " + Text(entry, "model"), () =>
        {
            container.IsVisible = !container.IsVisible;
            if (!container.IsVisible) key.Text = null;
            return Task.CompletedTask;
        }));
        parent.Children.Add(container);
    }
}
