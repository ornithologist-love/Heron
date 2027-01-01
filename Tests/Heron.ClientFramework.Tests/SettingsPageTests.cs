using Avalonia.Controls;
using Avalonia.Threading;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Runtime;
using Heron.ClientFramework.Shell;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class SettingsPageTests
{

    [Fact]
    [Anchor("Docs/client-framework.md#settings-pages")]
    public void SettingsPagesRespectOwnerLifetimeAndWaitForReleaseBeforeReopening()
    {
        HeadlessAppSupport.EnsureInitialized();
        var registry = new ClientPluginRegistry();
        var nav = new ShellSettingsNavigator();
        var created = 0;
        var released = 0;
        ClientSettingsContent Create()
        {
            created++;
            return new(new TextBlock(), new Button(), () => { released++; return ValueTask.CompletedTask; });
        }
        void Refresh() => nav.SetPluginGroups(registry.ImportVisible<ClientSettingsGroup>());
        var closed = new TaskCompletionSource();
        object? owner = new object();
        var homeCreated = 0;
        nav.AddPage("home", "Home", () =>
        {
            homeCreated++;
            return new(new TextBlock(), Release: () => new ValueTask(closed.Task));
        }, () => owner);
        registry.Changed += Refresh;
        using var first = registry.Export("one", "1.0.0", new ClientSettingsGroup("One", [new("page", "Page", Create)]));
        using var second = registry.Export("two", "1.0.0", new ClientSettingsGroup("Two", [new("page", "Page", Create)]));
        Assert.Equal(0, created);
        nav.Select("one/page");
        nav.Select("two/page");
        nav.Select("one/page");
        Assert.Equal(2, created);
        registry.SetHiddenOwners(["one"]);
        Assert.Equal("home", nav.Selected);
        Assert.Equal(1, released);
        nav.Select("two/page");
        Assert.Equal(2, created);
        second.Dispose();
        Assert.Equal("home", nav.Selected);
        Assert.Equal(2, released);

        var closing = nav.SuspendPagesAsync();
        nav.ResumePages();
        Assert.Equal(1, homeCreated);
        closed.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.True(closing.IsCompletedSuccessfully);
        Assert.Equal(2, homeCreated);
        owner = null;
        nav.RefreshPages();
        Assert.Null(nav.Selected);
    }

    [Fact]
    [Anchor("Docs/client-framework.md#settings-pages")]
    public void SectionTabsHostMappedPluginGroupsAndSupportDeepLinkSelection()
    {
        HeadlessAppSupport.EnsureInitialized();
        var registry = new ClientPluginRegistry();
        var nav = new ShellSettingsNavigator();
        var created = 0;
        var released = 0;
        ClientSettingsContent Create()
        {
            created++;
            return new(new TextBlock(), Release: () => { released++; return ValueTask.CompletedTask; });
        }

        nav.AddSection("general", "通用");
        nav.AddSection("ai", "AI");
        nav.AddPageToSection("general", "font", "字体", () => new(new TextBlock()));
        nav.Select("general");
        Assert.Equal("general", nav.Selected);

        void Refresh() => nav.SetPluginGroups(registry.ImportVisible<ClientSettingsGroup>(),
            (owner, group) => group.Title == "AI" ? "ai" : null);
        registry.Changed += Refresh;

        using var ai = registry.Export("ksf.ai", "1.0.0", new ClientSettingsGroup("AI", [
            new("general", "AI 设置", Create),
            new("plugins", "连接器", Create)
        ]));
        Assert.Equal(0, created);

        nav.Select("ksf.ai/plugins");
        Assert.Equal("ai", nav.Selected);
        Assert.Equal(2, created);

        registry.SetHiddenOwners(["ksf.ai"]);
        Assert.Equal("general", nav.Selected);
        Assert.Equal(2, released);
    }
}
