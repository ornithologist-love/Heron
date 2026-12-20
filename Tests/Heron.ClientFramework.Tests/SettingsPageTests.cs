using Avalonia.Controls;
using Avalonia.LogicalTree;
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
    public void SearchDoesNotActivatePagesOrPreventDirectNavigation()
    {
        HeadlessAppSupport.EnsureInitialized();
        var nav = new ShellSettingsNavigator();
        nav.EnableSearch("Search");
        nav.AddPage("one", "First", () => new(new TextBlock()));
        nav.Group("Tools");
        nav.AddPage("two", "Second", () => new(new TextBlock()));
        nav.Select("one");
        var input = nav.GetLogicalDescendants().OfType<TextBox>().Single();
        input.Text = "tools";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("one", nav.Selected);
        var buttons = nav.GetLogicalDescendants().OfType<Button>().Where(b => b.IsVisible).ToList();
        Assert.Equal("Second", Assert.Single(buttons).Content);
        nav.Select("two");
        nav.Select("one");
        Assert.Equal("one", nav.Selected);
        Assert.Equal("", input.Text);
    }

    [Fact]
    [Anchor("Docs/client-framework.md#settings-pages")]
    public void PluginPagesAreLazyScopedAndReleasedOnRemoval()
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
        nav.AddPage("home", "Home", () => new(new TextBlock()));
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
    }

    [Fact]
    [Anchor("Docs/client-framework.md#settings-pages")]
    public void ReopeningWaitsForPreviousReleaseAndLastPageCanDisappear()
    {
        HeadlessAppSupport.EnsureInitialized();
        var nav = new ShellSettingsNavigator();
        var closed = new TaskCompletionSource();
        object? owner = new object();
        var created = 0;
        nav.AddPage("only", "Only", () =>
        {
            created++;
            return new(new TextBlock(), Release: () => new ValueTask(closed.Task));
        }, () => owner);
        nav.RefreshPages();
        var closing = nav.SuspendPagesAsync();
        nav.ResumePages();
        Assert.Equal(1, created);
        closed.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.True(closing.IsCompletedSuccessfully);
        Assert.Equal(2, created);
        owner = null;
        nav.RefreshPages();
        Assert.Null(nav.Selected);
    }
}
