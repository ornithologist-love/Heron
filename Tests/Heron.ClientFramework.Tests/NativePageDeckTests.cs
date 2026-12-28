using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Heron.ClientFramework.Shell;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
[Anchor("Docs/client-framework.md")]
public sealed class NativePageDeckTests
{
    [Fact]
    public void CapacityEvictsLeastRecentlyUsedAndKeepsWarmViews()
    {
        var deck = Create(new Clock(), 2);
        var a = new Page(); var b = new Page(); var c = new Page();
        var aView = Select(deck, a);
        var bView = Select(deck, b);
        Assert.Same(aView, Select(deck, a));
        var cView = Select(deck, c);
        Assert.DoesNotContain(bView, deck.Children);
        Assert.Contains(aView, deck.Children);
        Assert.Contains(cView, deck.Children);
        Assert.Equal(2, deck.Children.Count);
    }

    [Fact]
    public void IdleTimeIsMeasuredFromLastDeactivationAndNeverExpiresActivePage()
    {
        var time = new Clock();
        var deck = Create(time);
        var first = Select(deck, new Page());
        time.Advance(deck.IdleTimeout * 2);
        deck.TrimCache();
        Assert.Same(first, Assert.Single(deck.Children));

        var second = Select(deck, new Page());
        time.Advance(deck.IdleTimeout - TimeSpan.FromSeconds(1));
        deck.TrimCache();
        Assert.Contains(first, deck.Children);
        time.Advance(TimeSpan.FromSeconds(1));
        deck.TrimCache();
        Assert.Same(second, Assert.Single(deck.Children));
    }

    [Fact]
    public void VetoAndMountedPagesStayAliveAndAFormerlyBusyViewCanExpire()
    {
        var time = new Clock();
        var deck = Create(time, 1);
        var busy = new Page { Busy = true };
        var pinned = Select(deck, busy);
        var mounted = new PluginPageViewModel(new("mounted", "Mounted", "", 0, () => new Border(), KeepMounted: true));
        var mountView = Select(deck, mounted);
        var active = Select(deck, new Page());
        time.Advance(deck.IdleTimeout);
        deck.TrimCache();
        Assert.Contains(pinned, deck.Children);
        Assert.Contains(mountView, deck.Children);
        busy.Busy = false;
        deck.TrimCache();
        Assert.DoesNotContain(pinned, deck.Children);
        Assert.Contains(mountView, deck.Children);
        Assert.Contains(active, deck.Children);
    }

    [Fact]
    public void PressureReleasesHiddenPagesEvenWithinCapacityAndHonorsGuards()
    {
        var deck = Create(new Clock());
        var guarded = Select(deck, new Page { Busy = true });
        var ordinary = Select(deck, new Page());
        var current = Select(deck, new Page());
        Assert.Equal(1, deck.ReleaseHiddenPages());
        Assert.DoesNotContain(ordinary, deck.Children);
        Assert.Contains(guarded, deck.Children);
        Assert.Contains(current, deck.Children);
    }

    [Fact]
    public void PressurePreservesTheSelectedPageWhileTheWholeDeckIsHidden()
    {
        var deck = Create(new Clock());
        var other = Select(deck, new Page());
        var selected = new Page();
        var selectedView = Select(deck, selected);
        deck.ActivePage = null;
        Assert.Equal(1, deck.ReleaseHiddenPages(selected));
        Assert.DoesNotContain(other, deck.Children);
        Assert.Same(selectedView, Assert.Single(deck.Children));
    }

    [Fact]
    public void RebuildKeepsModelStateAndReleasesOldDataContext()
    {
        var deck = Create(new Clock(), 1);
        var model = new Page();
        var page = new PluginPageViewModel(new("plugin", "Plugin", "", 0, () => View(model)));
        var old = Select(deck, page);
        model.Draft = "retained by the model";
        Select(deck, new Page());
        Assert.Null(old.DataContext);
        var rebuilt = Select(deck, page);
        Assert.NotSame(old, rebuilt);
        Assert.Same(model, rebuilt.DataContext);
        Assert.Equal(model.Draft, Assert.IsType<TextBlock>(rebuilt).Text);
        Assert.True(rebuilt.IsVisible);
    }

    [Fact]
    public void AttachedDeckAppliesCapacityAtTheEndOfNavigationWithoutResettingUnknownFactories()
    {
        var deck = Create(new Clock(), 1);
        var singleton = new Border();
        var unknown = new PluginPageViewModel(new("unknown", "Unknown", "", 0, () => singleton));
        var window = new Window { Content = deck };
        window.Show();
        try
        {
            deck.ActivePage = unknown;
            deck.ActivePage = new Page();
            var first = Assert.Single(deck.Children, child => child.IsVisible);
            deck.ActivePage = new Page();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(first, deck.Children);
            Assert.Contains(singleton, deck.Children);
            deck.ActivePage = unknown;
            Assert.Same(singleton, Assert.Single(deck.Children, child => child.IsVisible));
        }
        finally
        {
            window.Close();
            deck.Clear();
        }
    }

    [Fact]
    public void ExistingReleaseProtocolKeepsItsEagerDeactivationAndHonorsVeto()
    {
        var time = new Clock();
        var deck = Create(time);
        var mayRelease = false;
        var legacy = new PluginPageViewModel(new("legacy", "Legacy", "", 0, () => new Border())
            { TryReleaseView = _ => mayRelease });
        var view = Select(deck, legacy);
        legacy.IsActive = true;
        var other = new Page();
        Select(deck, other);
        legacy.IsActive = false;
        Assert.Contains(view, deck.Children);
        mayRelease = true;
        time.Advance(deck.IdleTimeout);
        deck.TrimCache();
        Assert.DoesNotContain(view, deck.Children);
        var fresh = Select(deck, legacy);
        legacy.IsActive = true;
        Select(deck, other);
        legacy.IsActive = false;
        Assert.DoesNotContain(fresh, deck.Children);
    }

    [Fact]
    public void SettingsCloseDropsContentAndAllowsFreshWindow()
    {
        HeadlessAppSupport.EnsureInitialized();
        var model = new Page();
        var body = new Border();
        var window = new ShellSettingsWindow(body: body) { DataContext = model };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        window.Close();
        Assert.True(closed);
        Assert.Null(window.Content);
        Assert.Null(window.DataContext);
        Assert.Null(body.Parent);
        var replacement = new ShellSettingsWindow(body: new Border()) { DataContext = model };
        replacement.Show();
        Assert.Same(model, replacement.DataContext);
        replacement.CloseForExit();
    }

    private static NativePageDeck Create(Clock time, int capacity = 3)
    {
        HeadlessAppSupport.EnsureInitialized();
        var deck = new NativePageDeck(time) { CacheCapacity = capacity, IdleTimeout = TimeSpan.FromMinutes(4) };
        deck.DataTemplates.Add(new FuncDataTemplate<Page>((page, _) => View(page!)));
        return deck;
    }

    private static Control Select(NativePageDeck deck, object key)
    {
        deck.ActivePage = key;
        deck.TrimCache();
        return Assert.Single(deck.Children, view => view.IsVisible);
    }

    private static Control View(Page model)
    {
        var view = new TextBlock { DataContext = model, Text = model.Draft };
        NativePageDeck.SetReleaseGuard(view, () => !model.Busy);
        return view;
    }

    private sealed class Page
    {
        public bool Busy { get; set; }
        public string? Draft { get; set; }
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }
}
