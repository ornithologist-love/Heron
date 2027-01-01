using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
#if DEBUG
    private sealed class ReloadableWindow : ShellWindow
    {
        public void ReloadHost()
        {
            Styles.Clear();
            RestoreShellLayout();
        }
    }

    [Fact]
    [Anchor("Docs/client-framework.md#desktop-hot-reload")]
    public void ReloadingHostKeepsNavigationAndFooterStyles()
    {
        HeadlessAppSupport.EnsureInitialized();
        var first = new NavigationItemViewModel { PageKey = "one", Title = "One" };
        var second = new NavigationItemViewModel { PageKey = "two", Title = "Two" };
        var window = new ReloadableWindow
        {
            NavigationItems = new[] { first, second },
            SelectedNavigationItem = first,
            Statuses = new[] { new ClientPluginStatus("sample", () => Task.CompletedTask) { IconContent = new Border() } }
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Button Capsule() => window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("statusCapsule"));
            var height = Capsule().Height;
            double.IsFinite(height).Should().BeTrue();
            window.ReloadHost();
            window.SelectedNavigationItem = second;
            Dispatcher.UIThread.RunJobs();
            var indicators = window.GetVisualDescendants().OfType<Border>()
                .Where(border => border.Classes.Contains("nav-indicator")).ToArray();
            indicators.Should().HaveCount(2);
            indicators.Single(border => border.Opacity > 0).DataContext.Should().BeSameAs(second);
            Capsule().Height.Should().Be(height);
        }
        finally { window.Close(); }
    }
#endif

    [Fact]
    [Anchor("Docs/client-framework.md")]
    public void SidePanelSharesWindowBoundsAndKeepsItsViewUntilReleased()
    {
        HeadlessAppSupport.EnsureInitialized();
        var window = new ShellWindow { Width = 1100, Height = 700 };
        var panel = new Border();
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var bounds = (window.Position, window.Width, window.Height, window.WindowState);
            window.ShowSidePanel(panel);
            Dispatcher.UIThread.RunJobs();
            (window.Position, window.Width, window.Height, window.WindowState).Should().Be(bounds);
            TopLevel.GetTopLevel(panel).Should().BeSameAs(window);
            window.HideSidePanel(panel);
            window.IsSidePanelOpen(panel).Should().BeFalse();
            TopLevel.GetTopLevel(panel).Should().BeSameAs(window);
            window.ShowSidePanel(panel);
            window.IsSidePanelOpen(panel).Should().BeTrue();
            window.HideSidePanel(panel, release: true);
            panel.Parent.Should().BeNull();
            (window.Position, window.Width, window.Height, window.WindowState).Should().Be(bounds);
        }
        finally { window.Close(); }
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
