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
using HeronAI.Sidebar;
using NativeSurface = Heron.ClientControls.Chrome.NativeSurface;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class FrameworkUiPitfallContractTests
{
    [Fact]
    [Anchor("Docs/client-framework.md#shellwindow-主窗口外壳")]
    public void SidebarRealizesActionsOnlyForTheirOwnerAndReleasesThemOnExit()
    {
        var source = new AISidebar(_ => Task.CompletedTask, _ => null, (_, _) => throw new InvalidOperationException());
        var row = new AISidebarRow("session", "Sample", "sample", MoreTitle: "Actions") { AgentCount = 1 };
        source.Rows.Add(new("heading", "Group", Searchable: true));
        source.Rows.Add(row);
        source.Rows.Add(new("session", "Other"));
        WithThemedWindow(() => new Window { Width = 280, Height = 400, Content = new WorkspaceSidebarView { DataContext = source } }, window =>
        {
            IEnumerable<Button> Buttons() => window.GetVisualDescendants().OfType<Button>();
            var target = Assert.Single(Buttons(), b => b.Classes.Contains("row") && ReferenceEquals(b.DataContext, row));
            Assert.Same(row, Assert.Single(Buttons(), b => b.Classes.Contains("listAction")).DataContext);
            bool HasActions() => Buttons().Any(b => b.Classes.Contains("tool") && ReferenceEquals(b.DataContext, row));
            Assert.False(HasActions());
            window.MouseMove(target.TranslatePoint(new Point(10, 10), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var panel = target.GetVisualAncestors().OfType<Panel>().First(p => p.Classes.Contains("entry"));
            Assert.Contains(Buttons(), b => b.Classes.Contains("tool") && ReferenceEquals(b.DataContext, row) && b.IsEffectivelyVisible);
            panel.Classes.Add("menuOpen");
            window.MouseMove(new Point(2, 380));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(HasActions());
            panel.Classes.Remove("menuOpen");
            window.UpdateLayout();
            Assert.False(HasActions());
        });
    }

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
    [Anchor("Docs/client-controls.md#native-popup-region")]
    public void OnlyTheBorderlessMenuHostOptsIntoTrayClipping()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithThemedWindow(() =>
        {
            var host = new Window
            {
                WindowDecorations = WindowDecorations.None, ShowInTaskbar = false,
                Content = new MenuFlyoutPresenter()
            };
            Assert.False(NativeSurface.GetClipToCard(host));
            return host;
        }, host => Assert.True(NativeSurface.GetClipToCard(host)));
        WithThemedWindow(() => new Window
        {
            WindowDecorations = WindowDecorations.None, ShowInTaskbar = false, Content = new Border()
        }, host => Assert.False(NativeSurface.GetClipToCard(host)));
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
