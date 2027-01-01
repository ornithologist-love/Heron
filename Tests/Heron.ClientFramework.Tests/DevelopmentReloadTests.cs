#if DEBUG
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Heron.ClientControls;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Plugins;
using Heron.ClientFramework.Runtime;
using Heron.ClientFramework.Shell;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
[Anchor("Docs/client-framework.md#desktop-hot-reload")]
public sealed class DevelopmentReloadTests
{
    private sealed class Activity : IClientPageActivity
    {
        public List<bool> Changes { get; } = [];
        public void SetPageActive(bool active) => Changes.Add(active);
    }

    [Fact]
    public void ViewRefreshRetainsModelAndActivityAndHonorsBusyAndFailedFactories()
    {
        HeadlessAppSupport.EnsureInitialized();
        var model = new Activity();
        var busy = true;
        var fail = false;
        var creates = 0;
        var page = new PluginPageViewModel(new("sample", "Sample", "", 1, () =>
        {
            creates++;
            if (fail) throw new InvalidOperationException("Invalid edit");
            var view = new Border { DataContext = model };
            NativePageDeck.SetReleaseGuard(view, () => !busy);
            return view;
        })) { IsActive = true };
        var deck = new NativePageDeck { ActivePage = page };
        var window = new Window { Content = deck };
        void Apply()
        {
            ViewHotReload.UpdateApplication([typeof(Border)]);
            Dispatcher.UIThread.RunJobs();
        }
        window.Show();
        try
        {
            var first = page.View;
            Apply();
            Assert.Equal(1, creates);
            busy = false;
            fail = true;
            Apply();
            Assert.Same(first, Assert.Single(deck.Children));
            Assert.Same(model, first.DataContext);
            fail = false;
            Apply();
            Assert.NotSame(first, page.View);
            Assert.Same(page.View, Assert.Single(deck.Children));
            Assert.Same(model, page.View.DataContext);
            Assert.Null(first.DataContext);
            Assert.Equal([true], model.Changes);
            deck.ActivePage = null;
            Apply();
            Assert.False(page.View.IsVisible);
            Assert.Equal([true, false], model.Changes);
        }
        finally { window.Close(); deck.Clear(); page.Dispose(); }
    }

    [Fact]
    public void PageReplacementRestoresFocusedUnboundTextOnlyForTheSamePage()
    {
        HeadlessAppSupport.EnsureInitialized();
        var draft = new TextBox { Name = "Draft", Text = "sample input" };
        var next = new TextBox { Name = "Draft" };
        static PluginPageViewModel Page(string id, TextBox editor) =>
            new(new(id, "Sample", "", 1, () => new Border { Child = editor })) { IsActive = true };
        using var original = Page("one", draft);
        using var replacement = Page("one", next);
        using var other = Page("two", new TextBox { Name = "Draft", Text = "other page" });
        var deck = new NativePageDeck { ActivePage = original };
        var window = new Window { Content = deck };
        window.Show();
        try
        {
            Assert.True(draft.Focus());
            draft.SelectionStart = 1;
            draft.SelectionEnd = 4;
            Assert.Null(deck.CaptureActiveView(id => id == "two"));
            draft.PasswordChar = '*';
            Assert.Null(deck.CaptureActiveView(_ => true));
            draft.PasswordChar = '\0';
            var restore = deck.CaptureActiveView(id => id == "one");
            Assert.NotNull(restore);
            deck.RemovePage(original);
            deck.ActivePage = other;
            restore();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("other page", ((TextBox)((Border)other.View).Child!).Text);
            deck.ActivePage = replacement;
            restore();
            Dispatcher.UIThread.RunJobs();
            Assert.True(next.IsFocused);
            Assert.Equal("sample input", next.Text);
            Assert.Equal((1, 4), (next.SelectionStart, next.SelectionEnd));
        }
        finally { window.Close(); deck.Clear(); }
    }

    [Fact]
    public void ActivePackagePageCanVetoReplacementAndIsReleasedOnlyOnce()
    {
        HeadlessAppSupport.EnsureInitialized();
        var busy = true;
        var released = 0;
        var source = new ClientPluginPage("sample", "Sample", "", 1, () => new Border())
        {
            TryReleaseView = _ =>
            {
                if (busy) return false;
                released++;
                return true;
            }
        };
        using var page = new PluginPageViewModel(source) { IsActive = true };
        var deck = new NativePageDeck { ActivePage = page };
        var original = page.View;
        Assert.False(page.TryReleaseForDevelopment(source));
        Assert.Same(original, Assert.Single(deck.Children));
        busy = false;
        Assert.False(page.TryReleaseForDevelopment(source with { }));
        Assert.True(page.TryReleaseForDevelopment(source));
        Assert.Empty(deck.Children);
        Assert.True(page.TryReleaseForDevelopment(source));
        Assert.Equal(1, released);
    }
}

[Anchor("Docs/client-framework.md#desktop-hot-reload")]
public sealed class DevelopmentLifecycleTests
{
    [Fact]
    public async Task ToolCallsAndReplacementExcludeEachOtherOnlyForTheSameOwner()
    {
        const string owner = "mock.tools";
        var registry = new ClientPluginRegistry();
        IClientToolCatalog catalog = registry;
        var work = new TaskCompletionSource<JsonElement>();
        using var tool = registry.RegisterTool(owner, new("pause", "Wait for a value",
            JsonSerializer.SerializeToElement(new { type = "object" }), (_, _, _) => work.Task));
        var workspace = Path.GetFullPath("mock-workspace");
        var list = await catalog.DispatchAsync(JsonSerializer.SerializeToElement(new { workspace, action = "list" }), default);
        var call = JsonSerializer.SerializeToElement(new
        {
            workspace, action = "invoke", name = "pause", id = list[0].GetProperty("id"), arguments = new { }
        });
        var pending = catalog.DispatchAsync(call, default);
        Assert.Null(registry.TryReserveToolReload(owner));
        using var other = registry.TryReserveToolReload("mock.other");
        Assert.NotNull(other);
        work.SetResult(JsonSerializer.SerializeToElement(7));
        Assert.Equal(7, (await pending).GetInt32());
        using (var reservation = registry.TryReserveToolReload(owner))
        {
            Assert.NotNull(reservation);
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DispatchAsync(call, default));
        }
        Assert.Equal(7, (await catalog.DispatchAsync(call, default)).GetInt32());
    }

    private sealed class Instance : IPluginInstance
    {
        public bool CanReloadForDevelopment { get; set; } = true;
        public int Starts, Stops;
        public Task StartAsync(CancellationToken token) { Starts++; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken token) { Stops++; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DevelopmentBuildPreservesOtherOwnersAndRollsBackToTheLastSuccessfulBuild()
    {
        var first = new PluginManifest { Id = "mock.one", Version = "1.0.0", HostAPI = "1",
            Modules = [new("module", "mock.dll", "Mock")] };
        var second = first with { Id = "mock.two" };
        var resolution = PluginDependencyGraph.Resolve([first, second], [first.Id, second.Id], "1");
        var current = new Instance { CanReloadForDevelopment = false };
        var other = new Instance();
        var replacement = new Instance();
        await using var lifecycle = new PluginLifecycle(resolution, m => m.Id == first.Id ? current : other);
        await lifecycle.EnableAsync(first.Id);
        await lifecycle.EnableAsync(second.Id);
        Assert.False(await lifecycle.TryApplyDevelopmentBuildAsync(first.Id, () => replacement, () => current = replacement));
        Assert.Equal(0, current.Stops);
        current.CanReloadForDevelopment = true;
        Assert.False(await lifecycle.TryRestartAsync(first.Id));
        Assert.True(await lifecycle.TryApplyDevelopmentBuildAsync(first.Id, () => replacement, () => current = replacement));

        var broken = new Instance();
        var restores = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.TryApplyDevelopmentBuildAsync(
            first.Id, () => broken, () => current = broken, () =>
            {
                if (++restores == 1) throw new InvalidOperationException("Page construction failed");
            }));
        Assert.Same(replacement, current);
        Assert.Equal(2, restores);
        Assert.Equal((2, 1), (replacement.Starts, replacement.Stops));
        Assert.Equal((1, 1), (broken.Starts, broken.Stops));
        Assert.Equal((1, 0), (other.Starts, other.Stops));
        Assert.All(lifecycle.GetStatus(), status =>
        {
            Assert.Equal(PluginState.Running, status.State);
            Assert.Equal("1.0.0", status.Version);
            Assert.False(status.CanRestart);
        });
    }
}
#endif
