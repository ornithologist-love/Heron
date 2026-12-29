using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls.Notifications;
using Heron.ClientControls.Tabs;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Shell;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class FrameworkUiPitfallContractTests
{
    [Fact]
    [Anchor("Docs/client-framework.md#shell-window")]
    public void ReplacingObservedContentReleasesTheOldAutomationSubtree()
    {
        var observed = new ContentPresenter();
        var untouched = new ContentPresenter();
        var panel = new StackPanel { Children = { observed, untouched } };
        WithThemedWindow(() => new ShellWindow { PageContent = panel }, window =>
        {
            var old = ReplaceContent(observed, window, observe: true);
            ReplaceContent(untouched, window, observe: false);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Reading GetChildren here would itself release the stale subtree.
            GC.Collect();
            Assert.False(old.IsAlive);
            Assert.Null(ControlAutomationPeer.FromElement(untouched));
            var peer = ControlAutomationPeer.FromElement(observed)!;
            var child = Assert.Single(peer.GetChildren());
            Assert.Same(observed.Child, Assert.IsAssignableFrom<ControlAutomationPeer>(child).Owner);
        });

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference ReplaceContent(ContentPresenter host, Window window, bool observe)
        {
            var old = new Border();
            host.Content = old;
            host.UpdateChild();
            window.UpdateLayout();
            if (observe)
                Assert.Single(ControlAutomationPeer.CreatePeerForElement(host)!.GetChildren());
            host.Content = new Border();
            host.UpdateChild();
            return new WeakReference(old);
        }
    }

    [Fact]
    [Anchor("Docs/client-controls.md#窗口外壳控件")]
    public void WorkspaceDropDownUsesOverlayWithoutChangingUnrelatedPopups()
    {
        var combo = new ComboBox { Classes = { "workspaceDropDown" }, ItemsSource = new[] { "A", "B" } };
        var native = new Popup();
        WithThemedWindow(() => new Window { Width = 240, Height = 160, Content = new Panel { Children = { combo, native } } }, window =>
        {
            var overlay = Assert.Single(combo.GetVisualDescendants().OfType<Popup>());
            Assert.True(overlay.ShouldUseOverlayLayer);
            Assert.False(overlay.WindowManagerAddShadowHint);
            Assert.False(native.ShouldUseOverlayLayer);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#语义样式与控件契约")]
    public void FocusSelectionAndTabResourcesFollowAccentAcrossThemeChanges()
    {
        string[] componentKeys =
        [
            "TextBoxFocusBorderBrush",
            "TextBoxSelectionBackground",
            "TabItemLinePipeSelectedBackground",
        ];
        var panel = new StackPanel();
        var probes = componentKeys.Select(key => (Key: key, Border: new Border())).ToArray();
        foreach (var (key, border) in probes)
        {
            border.Bind(Border.BackgroundProperty, new DynamicResourceExtension(key));
            panel.Children.Add(border);
        }

        WithThemedWindow(() => new Window { Content = panel }, window =>
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = variant;
                Assert.Equal(variant, panel.ActualThemeVariant);
                var accent = GetBrush(panel, "AccentBrush");
                foreach (var (key, border) in probes)
                {
                    Assert.True(ReferenceEquals(accent, border.Background),
                        $"{key} must resolve to {variant}'s AccentBrush after a theme switch.");
                }
            }
        });
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shell-window")]
    public void CustomShellTitleHidesSemiTitleAndKeepsStandardCaptionButtons()
    {
        var customTitle = new TextBlock { Text = "Sample title" };
        WithThemedWindow(() => new ShellWindow { Title = customTitle.Text, TitleContent = customTitle }, window =>
        {
            Assert.True(window.ExtendClientAreaToDecorationsHint);
            var root = window.GetVisualAncestors().LastOrDefault() ?? window;
            // Headless does not request caption chrome from the window. Enable its drawn decoration layer.
            var update = root.GetType().GetMethod("UpdateDrawnDecorations",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(update);
            var partsType = Nullable.GetUnderlyingType(update.GetParameters()[0].ParameterType)!;
            update.Invoke(root, [Enum.Parse(partsType, "TitleBar"), window.WindowState, window.WindowDecorationsTheme]);
            window.UpdateLayout();
            var parts = root.GetVisualDescendants().OfType<Control>().ToArray();
            var defaultTitle = Assert.Single(parts, part => part.Name == "PART_TitleTextPanel");
            var decorations = Assert.IsType<WindowDrawnDecorations>(defaultTitle.TemplatedParent);
            Assert.Contains(":has-titlebar", decorations.Classes);
            Assert.False(defaultTitle.IsVisible);
            Assert.Contains(customTitle, window.GetVisualDescendants());
            Assert.True(customTitle.IsEffectivelyVisible);

            foreach (var name in new[] { "PART_MinimizeButton", "PART_MaximizeButton", "PART_CloseButton" })
            {
                var button = Assert.Single(parts.OfType<Button>(), part => part.Name == name);
                Assert.True(button.IsEffectivelyVisible, $"{name} must remain visible with a custom title.");
            }
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#语义样式与控件契约")]
    public void PrimaryButtonPresenterKeepsSemanticColorsWhenHoveredAndPressed()
    {
        var button = new Button { Content = "Sample action", Classes = { "contentButton", "buttonPrimary" } };
        WithThemedWindow(() => new Window { Width = 320, Height = 200, Content = button }, window =>
        {
            var presenter = Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>(),
                part => part.Name == "PART_ContentPresenter");
            presenter.Transitions = null;
            var pointer = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
            Assert.True(pointer.HasValue);
            var foreground = GetBrush(button, "FgOnAccentBrush");

            window.MouseMove(pointer.Value);
            Assert.True(button.IsPointerOver);
            Assert.Same(GetBrush(button, "ButtonPrimaryHoverBrush"), presenter.Background);
            Assert.Same(foreground, presenter.Foreground);

            window.MouseDown(pointer.Value, MouseButton.Left);
            Assert.True(button.IsPressed);
            Assert.Same(GetBrush(button, "ButtonPrimaryPressedBrush"), presenter.Background);
            Assert.Same(foreground, presenter.Foreground);
            window.MouseUp(pointer.Value, MouseButton.Left);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void WorkspaceTabDragKeepsTheSelectedHeaderAndReportsTheCompletedOrder()
    {
        var first = new WorkspaceTab("First");
        var second = new WorkspaceTab("Second");
        var strip = new WorkspaceTabStrip();
        strip.Add(first);
        strip.Add(second);
        strip.SelectedTab = first;
        var orders = new List<WorkspaceTab[]>();
        strip.OrderChanged += () => orders.Add(strip.Tabs.ToArray());
        var selectionChanges = new List<WorkspaceTab?>();
        strip.SelectionChanged += selectionChanges.Add;

        WithThemedWindow(() => new Window { Width = 380, Height = 140, Content = strip }, window =>
        {
            var headerDetachments = 0;
            first.DetachedFromVisualTree += (_, _) => headerDetachments++;
            second.DetachedFromVisualTree += (_, _) => headerDetachments++;
            var start = first.SelectButton.TranslatePoint(new Rect(first.SelectButton.Bounds.Size).Center, window);
            var drop = second.CloseButton.TranslatePoint(new Rect(second.CloseButton.Bounds.Size).Center, window);
            Assert.True(start.HasValue && drop.HasValue);

            window.MouseMove(start.Value);
            window.MouseDown(start.Value, MouseButton.Left);
            Assert.True(strip.IsPointerInteractionActive);
            window.MouseMove(drop.Value);
            window.UpdateLayout();
            Assert.Equal(new[] { second, first }, strip.Tabs);
            Assert.Empty(orders);
            window.MouseUp(drop.Value, MouseButton.Left);

            Assert.False(strip.IsPointerInteractionActive);
            Assert.Same(first, strip.SelectedTab);
            Assert.Empty(selectionChanges);
            Assert.Equal(0, headerDetachments);
            Assert.Equal(new[] { second, first }, Assert.Single(orders));
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void WorkspaceTabCloseButtonDoesNotSelectOrStartReordering()
    {
        var first = new WorkspaceTab("First");
        var second = new WorkspaceTab("Second");
        var strip = new WorkspaceTabStrip();
        strip.Add(first);
        strip.Add(second);
        strip.SelectedTab = first;
        var closed = false;
        second.CloseButton.Click += (_, _) => closed = true;

        WithThemedWindow(() => new Window { Width = 380, Height = 140, Content = strip }, window =>
        {
            var close = second.CloseButton.TranslatePoint(new Rect(second.CloseButton.Bounds.Size).Center, window);
            Assert.True(close.HasValue);
            window.MouseMove(close.Value);
            window.MouseDown(close.Value, MouseButton.Left);
            Assert.False(strip.IsPointerInteractionActive);
            window.MouseUp(close.Value, MouseButton.Left);

            Assert.True(closed);
            Assert.Same(first, strip.SelectedTab);
        });
    }

    [Fact]
    [Anchor("Docs/client-framework.md#desktop-notifications")]
    public void DesktopNotificationWindowTightlyWrapsItsCard()
    {
        var shortHeight = MeasureNotification("First line.");
        var longHeight = MeasureNotification("First line.\nSecond line.\nThird line.\nFourth line.");

        Assert.True(longHeight > shortHeight, $"Multiline toast ({longHeight}) must grow beyond a short toast ({shortHeight}).");

        // The message already has its own scroll limit. Use a tall title to exercise the window limit.
        var tallTitle = string.Join('\n', Enumerable.Repeat("Sample notice", 80));
        MeasureNotification("Sample message", tallTitle, expectHeightLimit: true);
    }

    [Fact]
    [Anchor("Docs/client-framework.md#native-webview-page-visibility")]
    public void NativeWebViewIsVisibleOnlyWhileActiveAndContentIsReady()
    {
        HeadlessAppSupport.EnsureInitialized();
        var browser = new NativeWebView { IsVisible = false };
        var page = new Grid { Children = { browser } };

        NativeWebViewPageVisibility.SetIsActive(page, false);
        Assert.False(browser.IsVisible); // Inactive, loading.

        NativeWebViewPageVisibility.SetContentReady(browser, true);
        Assert.False(browser.IsVisible); // Navigation completes in the background.

        NativeWebViewPageVisibility.SetIsActive(page, true);
        Assert.True(browser.IsVisible);

        NativeWebViewPageVisibility.SetIsActive(page, false);
        Assert.False(browser.IsVisible); // Ready, but switched away.

        NativeWebViewPageVisibility.SetContentReady(browser, false);
        NativeWebViewPageVisibility.SetIsActive(page, true);
        Assert.False(browser.IsVisible); // Active, loading.

        NativeWebViewPageVisibility.SetContentReady(browser, true);
        Assert.True(browser.IsVisible);

        NativeWebViewPageVisibility.SetContentReady(browser, false);
        Assert.False(browser.IsVisible); // A new navigation starts while active.
    }

    private static double MeasureNotification(string message, string title = "Sample notice", bool expectHeightLimit = false)
    {
        double height = 0;
        WithThemedWindow(() => new DesktopNotificationWindow(title, message, DesktopNotificationKind.Information), window =>
        {
            Dispatcher.UIThread.RunJobs();
            var host = Assert.Single(window.GetVisualDescendants().OfType<ToastHost>());
            var card = Assert.Single(host.Items.OfType<ToastCard>());
            // Measure the settled card without advancing the transition clock.
            card.Transitions = null;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(card.Bounds.Height > 0, "The message card must complete layout.");
            Assert.True(Math.Abs(window.Bounds.Width - card.Bounds.Width) < 1,
                $"The desktop window ({window.Bounds.Width} DIP) must fit the card ({card.Bounds.Width} DIP).");
            var expectedHeight = Math.Min(card.DesiredSize.Height + host.Margin.Top + host.Margin.Bottom, window.MaxHeight);
            height = window.Bounds.Height;
            if (expectHeightLimit)
                Assert.True(double.IsFinite(window.MaxHeight) && Math.Abs(window.MaxHeight - height) < 1,
                    $"A tall toast must reach the finite window height limit. Limit: {window.MaxHeight} DIP. Height: {height} DIP.");
            Assert.True(Math.Abs(expectedHeight - height) < 1,
                $"The card and its margins need {expectedHeight} DIP, but the window is {height} DIP high.");
        });
        return height;
    }

    private static ISolidColorBrush GetBrush(Control control, string key)
    {
        Assert.True(control.TryFindResource(key, control.ActualThemeVariant, out var resource),
            $"{key} must resolve in {control.ActualThemeVariant}.");
        return Assert.IsAssignableFrom<ISolidColorBrush>(resource);
    }

    private static void WithThemedWindow(Func<Window> createWindow, Action<Window> verify)
    {
        HeadlessAppSupport.EnsureInitialized();
        var resources = Assert.IsType<ResourceDictionary>(
            AvaloniaXamlLoader.Load(new Uri("avares://Heron.ClientControls/Themes/Controls.axaml")));
        var dictionaries = Application.Current!.Resources.MergedDictionaries;
        dictionaries.Add(resources);
        Window? window = null;
        try
        {
            window = createWindow();
            window.RequestedThemeVariant = ThemeVariant.Light;
            window.Show();
            window.UpdateLayout();
            verify(window);
        }
        finally
        {
            window?.Close();
            dictionaries.Remove(resources);
        }
    }
}
