using Avalonia.Controls;
using HeronAI.Facade;
using Heron.ClientFramework.Abstractions;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Dialogs;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace Heron.ClientFramework.AI;

public static class AISettingsGroup
{
    public static ClientSettingsGroup Create(AIProductRuntime runtime, AIProductView page, Func<string, Task> open,
        Func<string, Control?>? providerIcon = null,
        Func<Func<Task>, Func<Button>, AISettingsView>? remote = null) =>
        Create(runtime, page, open, providerIcon, remote, null);

    public static ClientSettingsGroup Create(AIProductRuntime runtime, AIProductView page, Func<string, Task> open,
        Func<string, Control?>? providerIcon, Func<Func<Task>, Func<Button>, AISettingsView>? remote,
        Func<Func<string, Task>, Func<Task>, Func<Button>, AISettingsView>? agentTools)
    {
        async Task SettingsChanged()
        {
            if (page.IsReady) await page.RequestPresentationAsync("settings-refresh");
        }
        return new ClientSettingsGroup("AI", [
            SettingsPage("general", "AI 设置"), SettingsPage("models", "模型"), SettingsPage("plugins", "连接器"),
            SettingsPage("archived-sessions", "已归档的会话"),
            .. remote == null ? Array.Empty<ClientSettingsPage>() : new[] { SettingsPage("common-remote-machines", "远程机器") },
            SettingsPage("agent-presets", "Agent 预设"), SettingsPage("agent-tools", "Agent 工具")
        ]);

        ClientSettingsPage SettingsPage(string section, string title) => new(section, title, () =>
        {
            AISettingsView? view = null;
            async Task OpenSession(string id)
            {
                var settings = view == null ? null : TopLevel.GetTopLevel(view) as Window;
                settings?.Hide();
                try { await open(id); }
                catch { settings?.Show(); throw; }
            }

            view = section == "common-remote-machines"
                ? remote!(SettingsChanged, CreateRefreshButton)
                : section == "agent-tools" && agentTools != null
                ? agentTools(OpenSession, SettingsChanged, CreateRefreshButton)
                : new AISettingsView(runtime, section, OpenSession, SettingsChanged, CreateRefreshButton)
                {
                    UseHostTextFonts = true,
                    HostDisplayName = Heron.ClientFramework.Infrastructure.ClientHostProfile.DisplayName,
                    ConfirmArchivedSessionDeletion = ConfirmArchivedSessionDeletionAsync,
                    ConfirmDefaultFullAccess = (owner, message) => ShowDangerConfirmationAsync(owner, "设为默认完全权限？", message, "设为默认"),
                    ProviderIcon = providerIcon
                };
            return new(view, view.TakeHeaderActions());
        });
    }

    private static Button CreateRefreshButton() => new IconButton
    {
        Icon = new FluentIcon { Icon = Icon.ArrowSync },
        Text = "刷新",
        Classes = { "secondary", "buttonSmall" },
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
    };

    private static Task<bool> ConfirmArchivedSessionDeletionAsync(Window owner, string message) =>
        ShowDangerConfirmationAsync(owner, "删除本地会话", message, "确认删除");

    private static async Task<bool> ShowDangerConfirmationAsync(Window owner, string title, string message, string action)
    {
        var dialog = new ConfirmDialog(title, message, action, isDanger: true)
        {
            Height = double.NaN, SizeToContent = SizeToContent.Height, MinHeight = 180
        };
        await dialog.ShowDialog(owner);
        return dialog.Result;
    }

}
