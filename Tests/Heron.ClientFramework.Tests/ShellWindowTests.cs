using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentAssertions;
using Heron.ClientControls.Chrome;
using Heron.ClientControls.Dialogs;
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
    [Theory]
    [InlineData(true, false, 28, 88, 8, 24)]
    [InlineData(true, true, 28, 88, 8, 24)]
    [InlineData(false, false, 40, 8, 150, 32)]
    [InlineData(false, true, 40, 12, 150, 32)]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void CaptionPolicyKeepsSystemButtonsClearAndActionsClickable(
        bool mac, bool secondary, double height, double left, double right, double sidebarButtonSize)
    {
        HeadlessAppSupport.EnsureInitialized();
        var chrome = mac ? ShellWindowChrome.MacOS : ShellWindowChrome.Windows;
        var window = new Window();
        var action = new TitleBarButton();
        var content = new Grid { Children = { action } };
        var titleBar = new Border { Child = content };
        try
        {
            chrome.ConfigureWindow(window);
            chrome.Apply(window, titleBar, content, secondary);

            chrome.UseNativeTitleBar.Should().BeFalse();
            chrome.SidebarButtonSize.Should().Be(sidebarButtonSize);
            window.WindowDecorations.Should().Be(WindowDecorations.Full);
            window.ExtendClientAreaToDecorationsHint.Should().BeTrue();
            titleBar.Height.Should().Be(height);
            window.ExtendClientAreaTitleBarHeightHint.Should().Be(height);
            content.Margin.Should().Be(new Thickness(left, 0, right, 0));
            ShellWindowChrome.IsDragSurface(action, titleBar).Should().BeFalse();
            if (mac)
            {
                WindowDecorationProperties.GetElementRole(titleBar).Should().Be(WindowDecorationsElementRole.TitleBar);
                WindowDecorationProperties.GetElementRole(content).Should().Be(WindowDecorationsElementRole.TitleBar);
            }
            else
            {
                Win32Properties.GetNonClientHitTestResult(titleBar).Should().Be(Win32Properties.Win32HitTestValue.Caption);
                Win32Properties.GetNonClientHitTestResult(action).Should().Be(Win32Properties.Win32HitTestValue.Client);
            }
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void NativeCaptionKeepsTheMainToolbarInTheClientArea()
    {
        HeadlessAppSupport.EnsureInitialized();
        var chrome = ShellWindowChrome.Native;
        var window = new Window();
        var content = new Grid();
        var toolbar = new Border { Child = content };
        try
        {
            chrome.ConfigureWindow(window);
            chrome.Apply(window, toolbar, content);

            chrome.UseNativeTitleBar.Should().BeTrue();
            window.ExtendClientAreaToDecorationsHint.Should().BeFalse();
            window.WindowDecorations.Should().Be(WindowDecorations.Full);
            toolbar.Height.Should().Be(40);
            content.Margin.Should().Be(new Thickness(8, 0, 8, 0));
            WindowDecorationProperties.GetElementRole(toolbar).Should().NotBe(WindowDecorationsElementRole.TitleBar);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void ConfirmationDialogUsesNativeOwnerCenteredDecorations()
    {
        HeadlessAppSupport.EnsureInitialized();
        ShellDialog dialog = new ConfirmDialog();
        try
        {
            dialog.Should().BeAssignableTo<ShellWindowBase>();
            dialog.WindowStartupLocation.Should().Be(WindowStartupLocation.CenterOwner);
            dialog.WindowDecorations.Should().Be(WindowDecorations.Full);
            dialog.ExtendClientAreaToDecorationsHint.Should().BeFalse();
        }
        finally { dialog.Close(); }
    }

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
            Assert.Equal(window.ClientSize.Height - (OperatingSystem.IsMacOS() ? 28 : 40), available.Height);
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
    [Anchor("Docs/client-framework.md#shell-window")]
    public void MacAccountMenuFocusesFirstAvailableActionAndEscapeReturnsToAccount()
    {
        HeadlessAppSupport.EnsureInitialized();
        var action = new MenuCardItem { Text = "Open report" };
        var window = new ShellWindow(ShellWindowChrome.MacOS)
        {
            Width = 900, Height = 600, SidebarContent = new Border(), User = new ShellUser(),
            UserMenuItems =
            {
                new ShellThemeMenuItem { IsVisible = false },
                new MenuCardItem { Trailing = new Button { IsEnabled = false } },
                new MenuCardItem { IsEnabled = false },
                action,
                new MenuCardItem { Text = "Another action" }
            }
        };
        window.Show();
        try
        {
            var sidebar = ((ShellLayout)window.Content!).FindControl<ShellSidecar>("SidebarPanel")!;
            var account = sidebar.FindControl<Button>("UserMenuButton")!;
            account.Focus();
            window.IsUserMenuOpen = true;
            Dispatcher.UIThread.RunJobs();
            action.IsFocused.Should().BeTrue();

            action.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            window.IsUserMenuOpen.Should().BeFalse();
            account.IsFocused.Should().BeTrue();
        }
        finally { window.Close(); }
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void CaptionButtonsKeepTheirSizeAndCenterWhenSidebarToggles(bool mac)
    {
        HeadlessAppSupport.EnsureInitialized();
        var action = new TitleBarButton { Content = "Action" };
        var window = new ShellWindow(mac ? ShellWindowChrome.MacOS : ShellWindowChrome.Windows)
        {
            Width = 900, Height = 600, SidebarContent = new Border(), TitleBarActions = action,
        };
        window.Show();
        try
        {
            var layout = (ShellLayout)window.Content!;
            var header = layout.FindControl<Border>("TitleBar")!;
            var pin = layout.FindControl<Button>("PinButton")!;
            var theme = layout.FindControl<Button>("ThemeButton")!;
            var slot = layout.FindControl<ContentPresenter>("TitleActionsHost")!;
            header.Bounds.Height.Should().Be(mac ? 28 : 40);
            pin.Classes.Contains("iconOnly").Should().Be(!mac);
            pin.Margin.Left.Should().Be(mac ? 0 : 6);
            if (mac)
                WindowDecorationProperties.GetElementRole(slot).Should().Be(WindowDecorationsElementRole.User);
            else
                Win32Properties.GetNonClientHitTestResult(header).Should().Be(Win32Properties.Win32HitTestValue.Caption);

            foreach (var expanded in new[] { true, false, true })
            {
                window.State.IsSidebarPinnedExpanded = expanded;
                window.UpdateLayout();
                pin.Bounds.Size.Should().Be(mac ? new Size(24, 24) : new Size(32, 32));
                var mark = layout.FindControl<Image>(expanded ? "BrandIcon" : "CollapsedBrandIcon")!;
                var size = mac ? 20 : expanded ? 22 : 24;
                mark.Width.Should().Be(size);
                mark.Height.Should().Be(size);
                if (!mac)
                {
                    pin.CornerRadius.Should().Be(new CornerRadius(6));
                    Win32Properties.GetNonClientHitTestResult(pin).Should().Be(Win32Properties.Win32HitTestValue.Client);
                    continue;
                }
                pin.Bounds.Left.Should().Be(0);
                foreach (var button in new[] { pin, theme, action })
                {
                    button.Bounds.Height.Should().Be(24);
                    button.CornerRadius.Should().Be(new CornerRadius(12));
                    var center = button.TranslatePoint(new Point(0, button.Bounds.Height / 2), header);
                    center!.Value.Y.Should().Be(14);
                    center.Value.X.Should().BeGreaterThanOrEqualTo(88);
                    ShellWindowChrome.IsDragSurface(button, header).Should().BeFalse();
                }
            }
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void TitleBarDragIgnoresButtonsAndUserRegions()
    {
        HeadlessAppSupport.EnsureInitialized();
        var captionText = new TextBlock { Text = "Caption" };
        var button = new Button { Content = "Action" };
        var userText = new TextBlock { Text = "Interactive" };
        var userRegion = new Border { Child = userText };
        WindowDecorationProperties.SetElementRole(userRegion, WindowDecorationsElementRole.User);
        var header = new StackPanel { Children = { captionText, button, userRegion } };

        ShellWindowChrome.IsDragSurface(header, header).Should().BeTrue();
        ShellWindowChrome.IsDragSurface(captionText, header).Should().BeTrue();
        ShellWindowChrome.IsDragSurface(button, header).Should().BeFalse();
        ShellWindowChrome.IsDragSurface(userText, header).Should().BeFalse();
        ShellWindowChrome.IsDragSurface(new Border(), header).Should().BeFalse();
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public async Task SecondaryShellWindowsUseTheSharedTitleBarMetrics()
    {
        HeadlessAppSupport.EnsureInitialized();
        var owner = new Window();
        var settings = new ShellSettingsWindow();
        var diagnostics = new ShellDiagnosticsWindow(new FakeDiagnosticsWindow(), owner);
        try
        {
            var expectedHeight = OperatingSystem.IsMacOS() ? 28 : 40;
            var expectedLeft = OperatingSystem.IsMacOS() ? 88 : 12;
            foreach (var window in new ShellToolWindow[] { settings, diagnostics })
            {
                window.Should().BeAssignableTo<ShellWindowBase>();
                if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
                {
                    window.ExtendClientAreaToDecorationsHint.Should().BeFalse();
                    window.Content.Should().BeAssignableTo<ContentControl>();
                    continue;
                }
                window.ExtendClientAreaTitleBarHeightHint.Should().Be(expectedHeight);
                var header = (Border)((Grid)window.Content!).Children[0];
                header.Height.Should().Be(expectedHeight);
                var row = (Grid)header.Child!;
                row.Margin.Left.Should().Be(expectedLeft);
                row.ColumnSpacing.Should().Be(8);
                var icon = row.Children.OfType<Image>().Single();
                icon.Width.Should().Be(20);
                icon.Height.Should().Be(20);
                row.Children.OfType<TextBlock>().Single().FontWeight.Should().Be(FontWeight.SemiBold);
                if (OperatingSystem.IsMacOS()) header.BorderThickness.Should().Be(default(Thickness));
            }
        }
        finally
        {
            settings.CloseForExit();
            diagnostics.CloseForExit();
            await diagnostics.ReleaseAsync();
            owner.Close();
        }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void ToolWindowKeepsBodyAndFollowsTitleUnlessHeaderIsOverridden()
    {
        HeadlessAppSupport.EnsureInitialized();
        var body = new Border();
        var window = new ShellToolWindow { Title = "Initial", Body = body, Width = 640, Height = 400 };
        window.Show();
        try
        {
            var native = !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS();
            var shell = window.Content;
            void CheckTitle(string title)
            {
                window.UpdateLayout();
                window.Content.Should().BeSameAs(shell);
                TopLevel.GetTopLevel(body).Should().BeSameAs(window);
                if (native)
                {
                    ((ContentControl)window.Content!).Content.Should().BeSameAs(body);
                    return;
                }
                var root = (Grid)window.Content!;
                var header = (Border)root.Children[0];
                ((Grid)header.Child!).Children.OfType<TextBlock>().Single().Text.Should().Be(title);
            }

            CheckTitle("Initial");
            window.Title = "New";
            CheckTitle("New");
            window.HeaderTitle = "Header";
            window.Title = "External";
            window.Title.Should().Be("External");
            CheckTitle("Header");
            window.HeaderTitle = null;
            CheckTitle("External");

            var replacement = new Border();
            window.Body = replacement;
            window.UpdateLayout();
            TopLevel.GetTopLevel(body).Should().BeNull();
            TopLevel.GetTopLevel(replacement).Should().BeSameAs(window);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void DetachedLogXamlKeepsTheFrameAndReleasesThePanel()
    {
        HeadlessAppSupport.EnsureInitialized();
        var log = new LogWindow();
        var panel = new Border();
        try
        {
            log.Body.Should().BeOfType<Border>();
            log.ShowInTaskbar.Should().BeTrue();
            log.ExtendClientAreaToDecorationsHint.Should().Be(OperatingSystem.IsMacOS());
            log.AttachLogPanel(panel);
            log.Show();
            TopLevel.GetTopLevel(panel).Should().BeSameAs(log);
            Control? returned = null;
            log.Closed += (_, _) => returned = log.DetachLogPanel();
            log.Close();
            returned.Should().BeSameAs(panel);
            var originalHost = new Border { Child = returned };
            originalHost.Child.Should().BeSameAs(panel);
        }
        finally { log.Close(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Anchor("Docs/client-framework.md#shell-title-bar")]
    public void ToolOverlayCoversTheWholeWindowWithoutReplacingItsBody(bool native)
    {
        HeadlessAppSupport.EnsureInitialized();
        var body = new Border();
        var window = new ShellToolWindow(native ? ShellWindowChrome.Native : ShellWindowChrome.MacOS)
            { Body = body, Width = 640, Height = 400 };
        var overlay = new Border();
        window.Show();
        try
        {
            window.OverlayContent = overlay;
            window.UpdateLayout();
            Grid.GetRowSpan(overlay).Should().Be(native ? 1 : 2);
            overlay.Bounds.Size.Should().Be(window.ClientSize);
            window.OverlayContent = null;
            window.UpdateLayout();
            TopLevel.GetTopLevel(overlay).Should().BeNull();
            TopLevel.GetTopLevel(body).Should().BeSameAs(window);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-window")]
    public void SettingsCloseHidesAndReopensTheSameBodyUntilExit()
    {
        HeadlessAppSupport.EnsureInitialized();
        var owner = new ShellWindow();
        var body = new Border();
        var settings = new ShellSettingsWindow(body: body);
        var closed = 0;
        settings.Closed += (_, _) => closed++;
        owner.Show();
        try
        {
            settings.Show(owner);
            settings.Close();
            settings.IsVisible.Should().BeFalse();
            closed.Should().Be(0);
            settings.Show(owner);
            settings.IsVisible.Should().BeTrue();
            TopLevel.GetTopLevel(body).Should().BeSameAs(settings);
        }
        finally
        {
            settings.CloseForExit();
            owner.Close();
        }
        closed.Should().Be(1);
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
            first.Close();
            first.IsVisible.Should().BeFalse();
            source.ClosedCount.Should().Be(0);
            var reopened = manager.OpenOrShow("ai", source, owner);
            reopened.Should().BeSameAs(first);
            reopened.IsVisible.Should().BeTrue();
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
