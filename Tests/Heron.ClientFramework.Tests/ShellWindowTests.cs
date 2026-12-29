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
