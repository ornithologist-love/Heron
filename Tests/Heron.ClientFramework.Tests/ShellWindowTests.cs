using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentAssertions;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Runtime;
using Heron.ClientFramework.Shell;
using Semi.Avalonia;
using Xunit;

namespace Heron.ClientFramework.Tests;

internal static class HeadlessAppSupport
{
    public static void EnsureInitialized()
    {
        if (Application.Current != null) return;
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions())
            .SetupWithoutStarting();
        Application.Current!.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Heron.ClientControls/"))
        {
            Source = new Uri("avares://Heron.ClientControls/Themes/Controls.axaml")
        });
        Application.Current.Styles.Add(new SemiTheme());
        Application.Current.Styles.Add(new StyleInclude(new Uri("avares://Heron.ClientControls/"))
        {
            Source = new Uri("avares://Heron.ClientControls/Themes/HeronTheme.axaml")
        });
    }
}

// ThemeService is process state; this class owns every test that changes it.
[Collection(nameof(ShellWindowTests))]
public sealed class ShellWindowTests
{
    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void MinimalShellGivesUnusedSideAndFooterSpaceBackToThePage()
    {
        HeadlessAppSupport.EnsureInitialized();
        var body = new Border();
        var items = new System.Collections.ObjectModel.ObservableCollection<NavigationItemViewModel>();
        var window = new ShellWindow { Title = "Sample", Width = 900, Height = 600, PageContent = body, NavigationItems = items };
        window.Show();
        try
        {
            var layout = (ShellLayout)window.Content!;
            layout.FindControl<Border>("PageSurface")!.Transitions = null;
            window.UpdateLayout();
            var available = body.Bounds.Size;
            Assert.Equal(window.ClientSize.Width, available.Width);
            Assert.Equal(window.ClientSize.Height - 40, available.Height);
            items.Add(new() { PageKey = "sample", Title = "Sample" });
            window.FooterContent = new TextBlock();
            window.UpdateLayout();
            Assert.True(body.Bounds.Width < available.Width);
            Assert.True(body.Bounds.Height < available.Height);
            items.Clear();
            window.FooterContent = null;
            window.UpdateLayout();
            Assert.Equal(available, body.Bounds.Size);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void ReplacingAndDisposingShellBindingsKeepsNavigationAndThemeAttached()
    {
        HeadlessAppSupport.EnsureInitialized();
        using var first = new ShellState(pinned: false);
        using var second = new ShellState(pinned: true);
        var pages = new[] { new NavigationItemViewModel { Title = "One" }, new NavigationItemViewModel { Title = "Two" } };
        var window = new ShellWindow { Width = 900, Height = 640, NavigationItems = pages };
        var fallback = window.State;
        var theme = new ShellThemeMenuItem();
        window.UserMenuItems.Add(theme);
        window.NavigationItemMoved += (_, _) => { };
        window.Show();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var old = window.Bind(ShellWindow.StateProperty, new Avalonia.Data.Binding { Source = first });
                window.State.Should().BeSameAs(first);
                using (window.Bind(ShellWindow.StateProperty, new Avalonia.Data.Binding { Source = second }))
                {
                    window.State.Should().BeSameAs(second);
                    window.State.IsSidebarPinnedExpanded.Should().BeTrue();
                    theme.Text.Should().Be(second.ThemeText);
                }
                window.State.Should().BeSameAs(fallback);
                window.UpdateLayout();
                var index = i % pages.Length;
                var list = ((ShellLayout)window.Content!).FindControl<ShellSidecar>("SidebarPanel")!.FindControl<ListBox>("NavigationList")!;
                var item = list.ContainerFromIndex(index)!;
                var point = item.TranslatePoint(new Point(12, item.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.SelectedNavigationItem.Should().BeSameAs(pages[index]);
            }
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void SidePanelSharesTheWindowAndPreservesItsContentAcrossToggles()
    {
        HeadlessAppSupport.EnsureInitialized();
        var window = new ShellWindow { Width = 800, Height = 620 };
        var panel = new Border();
        var presenter = new FacePresenter(Microsoft.Extensions.Logging.Abstractions.NullLogger<FacePresenter>.Instance);
        presenter.AttachWorkBench(window);
        presenter.SetAIChatFactory(() => panel);
        window.Show();
        try
        {
            var original = (window.Position, window.ClientSize);
            presenter.Apply(AppPresentation.PresentAIChat);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            TopLevel.GetTopLevel(panel).Should().BeSameAs(window);
            panel.Bounds.Width.Should().BePositive();
            window.ClientSize.Width.Should().BeGreaterThanOrEqualTo(original.ClientSize.Width);
            presenter.Apply(AppPresentation.ConcealAIChat);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            panel.IsEffectivelyVisible.Should().BeFalse();
            (window.Position, window.ClientSize).Should().Be(original);
            presenter.SetAIChatFactory(() => throw new InvalidOperationException("Panel recreated"));
            presenter.Apply(AppPresentation.PresentAIChat);
            panel.IsEffectivelyVisible.Should().BeTrue();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var columns = ((ShellLayout)window.Content!).FindControl<Grid>("WorkspaceColumns")!.ColumnDefinitions;
            var total = window.ClientSize.Width;
            columns[0].ActualWidth.Should().BeApproximately(original.ClientSize.Width, 1);
            var previous = panel.Bounds.Width;
            columns[2].Width = new GridLength(previous - 80);
            window.UpdateLayout();
            var body = columns[0].ActualWidth;
            var side = panel.Bounds.Width;
            side.Should().BeApproximately(previous - 80, 1);
            window.ClientSize.Width.Should().Be(total);
            presenter.Apply(AppPresentation.ConcealAIChat);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.ClientSize.Width.Should().BeApproximately(body, 1);
            presenter.Apply(AppPresentation.PresentAIChat);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.ClientSize.Width.Should().BeApproximately(total, 1);
            panel.Bounds.Width.Should().BeApproximately(side, 1);
            columns[2].Width = new GridLength(previous + 40);
            window.UpdateLayout();
            window.ClientSize.Width.Should().BeApproximately(total, 1);
            presenter.Apply(AppPresentation.ConcealAIChat);
            Dispatcher.UIThread.RunJobs();
            window.ClientSize.Width.Should().BeApproximately(original.ClientSize.Width - 40, 1);
            presenter.Apply(AppPresentation.TearDown);
            TopLevel.GetTopLevel(panel).Should().BeNull();
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void SidebarTogglePersistsAndKeepsContentAlignedWithNavigation()
    {
        var persisted = new List<bool>();
        using var state = new ShellState(pinned: false, persistPinned: persisted.Add);

        state.IsSidebarExpanded.Should().BeFalse();
        state.SidebarWidth.Should().Be(ShellState.CollapsedSidebarWidth);

        state.SidebarContentMargin.Left.Should().Be(ShellState.CollapsedSidebarWidth);

        state.ToggleSidebarPinnedCommand.Execute(null);
        state.IsSidebarExpanded.Should().BeTrue();
        state.SidebarContentMargin.Left.Should().Be(ShellState.ExpandedSidebarWidth);
        persisted.Should().Equal(true);

        state.ToggleSidebarPinnedCommand.Execute(null);
        persisted.Should().Equal(true, false);
        state.SidebarContentMargin.Left.Should().Be(ShellState.CollapsedSidebarWidth);
        state.IsSidebarExpanded.Should().BeFalse();
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void ThemeModeIsThreeStatePersistedAndLabelledByTheHost()
    {
        var saved = new List<string>();
        var root = Path.Combine(Path.GetTempPath(), "heron-shell-" + Guid.NewGuid().ToString("N"));
        ClientHostProfile.Configure("Test", "Test", "Test", root, root, saved.Add);
        ThemeService.Initialize("system", "dark");
        using var state = new ShellState(new ShellText { ThemeLight = "Day", ThemeDark = "Night" });

        state.ThemeMode.Should().Be("system");
        state.IsDarkTheme.Should().BeTrue("system mode follows the reported system theme");
        state.ThemeText.Should().Be("跟随系统");

        state.SelectTheme("light");
        state.ThemeText.Should().Be("Day");
        state.IsDarkTheme.Should().BeFalse();
        ThemeService.UpdateSystemTheme("dark");
        state.IsDarkTheme.Should().BeFalse("an explicit choice ignores system changes");

        state.SelectTheme("dark");
        state.ThemeText.Should().Be("Night");
        state.SelectTheme("unknown");
        state.ThemeMode.Should().Be("system");
        saved.Should().Equal("light", "dark", "system");
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void UserMenuKeepsHostOrderAndAddsTheThemeEntryOnlyWhenTheHostDidNotPlaceIt()
    {
        ShellMenuSlots.Compose(["settings", "hidden", "sign-out"], e => e == "theme", () => "theme")
            .Should().Equal("theme", "settings", "hidden", "sign-out");
        ShellMenuSlots.Compose(["startup", "theme", "settings"], e => e == "theme", () => "other")
            .Should().Equal("startup", "theme", "settings");
        ShellMenuSlots.Compose(Array.Empty<string>(), e => e == "theme", () => "theme")
            .Should().Equal("theme");
    }

    [Fact]
    [Anchor("Docs/client-plugins.md#侧栏图标")]
    public void PackageNavigationMasksBelongToTheRegisteredPageAndAreOptional()
    {
        HeadlessAppSupport.EnsureInitialized();
        var registry = new ClientPluginRegistry();
        var page = new ClientPluginPage("sample", "Sample", "Home", 1, () => new Border());
        var directory = Directory.CreateTempSubdirectory("heron-navigation-");
        var path = Path.Combine(directory.FullName, "navigation.png");
        try
        {
            using (registry.RegisterPage("sample.plugin", page, directory.FullName))
            {
                Assert.Null(registry.GetNavigationIcons(page.Id));
                File.WriteAllText(path, "invalid image");
                Assert.Null(registry.GetNavigationIcons(page.Id));

                // Synthetic 2 x 4 RGBA PNG.
                var png = Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAAECAYAAACk7+45AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUA" +
                    "AAAJcEhZcwAADsMAAA7DAcdvqGQAAAASSURBVBhXY2DACv7///8fzgEALfYD/dKmbKAAAAAASUVORK5CYII=");
                File.WriteAllBytes(path, png);
                var masks = registry.GetNavigationIcons(page.Id);
                Assert.NotNull(masks);
                Assert.Equal(new RelativeRect(0, 0, 1, 0.5, RelativeUnit.Relative), masks.Value.Regular.SourceRect);
                Assert.Equal(new RelativeRect(0, 0.5, 1, 0.5, RelativeUnit.Relative), masks.Value.Filled.SourceRect);
            }
            Assert.Null(registry.GetNavigationIcons(page.Id));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void ShellWindowAppliesBuiltInDefaultAndOverriddenShellBranding()
    {
        HeadlessAppSupport.EnsureInitialized();
        ShellBranding.ResetToDefaults();
        try
        {
            var defaultWindow = new ShellWindow();
            defaultWindow.Icon.Should().NotBeNull();
            defaultWindow.TitleIcon.Should().NotBeNull();
            new ShellUser().Avatar.Should().BeSameAs(defaultWindow.TitleIcon);

            using var bitmap = new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            var windowIcon = new WindowIcon(bitmap);
            ShellBranding.Configure(windowIcon, bitmap);

            var window = new ShellWindow();
            window.Icon.Should().BeSameAs(windowIcon);
            window.TitleIcon.Should().BeSameAs(bitmap);
            new ShellUser().Avatar.Should().BeSameAs(bitmap);

            using var overrideImage = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            window.TitleIcon = overrideImage;
            window.TitleIcon.Should().BeSameAs(overrideImage);
        }
        finally
        {
            ShellBranding.ResetToDefaults();
        }
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public async Task DiagnosticsManagerDeduplicatesWindowsAndReleasesPanelsOnShutdown()
    {
        HeadlessAppSupport.EnsureInitialized();
        var owner = new ShellWindow();
        owner.Show();
        var source = new FakeDiagnosticsWindow();
        var manager = new ShellDiagnosticsManager();
        try
        {
            var first = manager.OpenOrShow("ai", source, owner);
            var second = manager.OpenOrShow("ai", source, owner);
            first.Should().BeSameAs(second);
            source.OpenCount.Should().Be(1);
            source.ClosedCount.Should().Be(0);

            await manager.CloseAndReleaseAllAsync();
            Dispatcher.UIThread.RunJobs();
            source.ClosedCount.Should().Be(1);
            manager.OpenKeys.Should().BeEmpty();
        }
        finally
        {
            owner.Close();
        }
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void RegistryImportVisibleFiltersHiddenOwners()
    {
        var registry = new ClientPluginRegistry();
        var first = new FakeDiagnosticsWindow();
        var second = new FakeDiagnosticsWindow();
        using var reg1 = registry.Export<IClientDiagnosticsWindow>("alpha", "1.0.0", first);
        using var reg2 = registry.Export<IClientDiagnosticsWindow>("beta", "1.0.0", second);

        registry.ImportVisible<IClientDiagnosticsWindow>().Select(x => x.Owner).Should().Equal("alpha", "beta");

        registry.SetHiddenOwners(["alpha"]);
        registry.ImportVisible<IClientDiagnosticsWindow>().Select(x => x.Owner).Should().Equal("beta");
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void NativePageDeckKeepsVisitedPagesMountedAndSwitchesByVisibility()
    {
        HeadlessAppSupport.EnsureInitialized();
        var deck = new NativePageDeck();
        var firstBuilds = 0;
        var secondBuilds = 0;
        var first = new PluginPageViewModel(new ClientPluginPage("first", "First", "Home", 1, () =>
        {
            firstBuilds++;
            return new Border { Name = "FirstView" };
        }));
        var second = new PluginPageViewModel(new ClientPluginPage("second", "Second", "Settings", 2, () =>
        {
            secondBuilds++;
            return new Border { Name = "SecondView" };
        }));

        deck.ActivePage = first;
        firstBuilds.Should().Be(1);
        deck.Children.Should().ContainSingle();
        deck.Children[0].IsVisible.Should().BeTrue();
        deck.IsVisible.Should().BeTrue();

        deck.ActivePage = second;
        secondBuilds.Should().Be(1);
        deck.Children.Should().HaveCount(2, "switching tabs keeps visited native views mounted");
        deck.Children[0].IsVisible.Should().BeFalse();
        deck.Children[1].IsVisible.Should().BeTrue();

        deck.ActivePage = first;
        firstBuilds.Should().Be(1, "returning to a visited tab reuses the mounted view");
        deck.Children[0].IsVisible.Should().BeTrue();
        deck.Children[1].IsVisible.Should().BeFalse();

        deck.ActivePage = null;
        deck.IsVisible.Should().BeFalse("hiding native pages when a KeepMounted page is active leaves views mounted");
        deck.Children.Should().HaveCount(2);
        deck.Children.Should().OnlyContain(c => !c.IsVisible);

        deck.RemovePage(second);
        deck.Children.Should().ContainSingle();

        deck.Clear();
        deck.Children.Should().BeEmpty();
    }

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void NativePageDeckEvictsOnlyReleasedPluginViews()
    {
        HeadlessAppSupport.EnsureInitialized();
        var allowRelease = false;
        var page = new PluginPageViewModel(new ClientPluginPage("sample", "Sample", "Home", 1, () => new Border())
        {
            TryReleaseView = _ => allowRelease
        });
        var deck = new NativePageDeck { ActivePage = page };
        page.IsActive = true;
        var first = page.View;

        deck.ActivePage = null;
        page.IsActive = false;
        deck.ActivePage = page;
        page.IsActive = true;
        deck.Children.Single().Should().BeSameAs(first);

        allowRelease = true;
        deck.ActivePage = null;
        page.IsActive = false;
        deck.Children.Should().BeEmpty();
        deck.ActivePage = page;
        deck.Children.Single().Should().NotBeSameAs(first);
        deck.Children.Single().Should().BeSameAs(page.View);
    }

    private sealed class FakeDiagnosticsWindow : IClientDiagnosticsWindow
    {
        public string Title => "Test Diagnostics";
        public int OpenCount { get; private set; }
        public int ClosedCount { get; private set; }

        public IClientDiagnosticsPanel OpenPanel()
        {
            OpenCount++;
            return new FakePanel();
        }

        public ValueTask ClosePanelAsync(IClientDiagnosticsPanel panel, CancellationToken cancellationToken)
        {
            ClosedCount++;
            return ValueTask.CompletedTask;
        }

        private sealed class FakePanel : IClientDiagnosticsPanel
        {
            public Control View { get; } = new TextBlock { Text = "Panel" };
        }
    }
}
