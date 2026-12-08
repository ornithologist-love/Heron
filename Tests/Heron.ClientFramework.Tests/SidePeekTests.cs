using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls.Overlays;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class SidePeekTests
{
    private static readonly Uri ThemeDirectory = new("avares://Heron.ClientControls/Themes/");

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void OpeningShowsThePaneAndClosingWithoutAnimationRaisesClosedImmediately()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample", Detail = "Detail" };
        var closing = 0;
        var closed = 0;
        peek.Closing += (_, _) => closing++;
        peek.Closed += (_, _) => closed++;
        WithPeek(peek, _ =>
        {
            Assert.False(peek.IsVisible);

            peek.Open();
            Dispatcher.UIThread.RunJobs();
            Assert.True(peek.IsVisible);
            Assert.True(peek.IsOpen);
            Assert.Equal(0, closing);
            Assert.Equal(0, closed);
            Assert.True(Panel(peek).IsHitTestVisible);

            peek.Close(animate: false);
            Assert.False(peek.IsOpen);
            Assert.False(peek.IsVisible);
            Assert.Equal(1, closing);
            Assert.Equal(1, closed);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void ClosingAnimatesOutAndReopeningCancelsThePendingClose()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample" };
        var closed = 0;
        peek.Closed += (_, _) => closed++;
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();

            peek.Close();
            // Closing fires at once so in-flight work can be cancelled; the pane stays until the slide-out ends.
            Assert.False(peek.IsOpen);
            Assert.True(peek.IsVisible);
            Assert.Equal(0, closed);

            peek.Open();
            Dispatcher.UIThread.RunJobs();
            PumpFor(400);
            Assert.True(peek.IsOpen);
            Assert.True(peek.IsVisible);
            Assert.Equal(0, closed);

            peek.Close();
            PumpFor(400);
            Assert.False(peek.IsVisible);
            Assert.Equal(1, closed);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void ClosingDuringTheSlideOutFinishesImmediately()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample" };
        var closed = 0;
        peek.Closed += (_, _) => closed++;
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();

            peek.Close();
            Assert.True(peek.IsVisible);

            peek.Close(animate: false);
            Assert.False(peek.IsVisible);
            Assert.Equal(1, closed);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void PaneWidthDefaultsToHalfTheHostAndClampsToTheReservedWidth()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample", MinPaneWidth = 200, ReservedHostWidth = 80 };
        WithPeek(peek, window =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();
            var hostWidth = peek.Bounds.Width;
            Assert.True(hostWidth > 0);
            var panel = Panel(peek);
            Assert.Equal(Math.Max(200, hostWidth * .5), panel.Width);

            // A wider request cannot eat the width reserved for the page behind the pane.
            peek.PaneWidth = hostWidth;
            Assert.Equal(hostWidth - 80, panel.Width);

            // A narrower request still respects the minimum.
            peek.PaneWidth = 10;
            Assert.Equal(200, panel.Width);
            window.UpdateLayout();
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void KeyboardResizesThePaneInFixedStepsAndWritesBackTheClampedWidth()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample", MinPaneWidth = 200, ReservedHostWidth = 80 };
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();
            var panel = Panel(peek);
            var handle = ResizeHandle(peek);
            var start = panel.Width;

            handle.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });
            Assert.Equal(start + 24, panel.Width);
            Assert.Equal(panel.Width, peek.PaneWidth);

            handle.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.Equal(start, panel.Width);

            peek.IsResizable = false;
            Assert.False(handle.IsVisible);
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void StatusPanelAndHeaderActionsFollowTheCallerState()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample" };
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();
            var status = StatusPanel(peek);
            Assert.False(status.IsVisible);
            Assert.False(HeaderActions(peek).IsVisible);

            peek.StatusMessage = "正在加载…";
            peek.IsBusy = true;
            Assert.True(status.IsVisible);
            Assert.True(status.GetVisualDescendants().OfType<ProgressBar>().Single().IsVisible);

            peek.StatusMessage = null;
            Assert.False(status.IsVisible);

            peek.HeaderActions = new Button { Content = "更多" };
            Assert.True(HeaderActions(peek).IsVisible);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void PaneSurfaceUsesSemanticTokensInBothThemes(bool dark)
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample" };
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();
            var panel = Panel(peek);
            Assert.Same(Brush(panel, "BgContentBrush"), panel.Background);
            Assert.Same(Brush(panel, "BorderDefaultBrush"), panel.BorderBrush);
            Assert.Null(panel.Parent is Panel root ? root.Background : null);
        }, dark);
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void CloseButtonAndResizeHandleExposeTheirAccessibleNames()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample" };
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("关闭侧边浮层", AutomationProperties.GetName(CloseButton(peek)));
            Assert.Equal("调整侧边浮层宽度", AutomationProperties.GetName(ResizeHandle(peek)));
            Assert.Equal("Sample", AutomationProperties.GetName(peek));

            AutomationProperties.SetName(peek, "Explicit name");
            peek.Title = "Changed";
            Assert.Equal("Explicit name", AutomationProperties.GetName(peek));
        });
    }

    [Fact]
    [Anchor("Docs/client-controls.md#side-peek")]
    public void EscapeInsideThePaneClosesIt()
    {
        HeadlessAppSupport.EnsureInitialized();
        var peek = new SidePeek { Title = "Sample" };
        WithPeek(peek, _ =>
        {
            peek.Open();
            Dispatcher.UIThread.RunJobs();

            CloseButton(peek).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.False(peek.IsOpen);
        });
    }

    private static Border Panel(SidePeek peek) => Part<Border>(peek, "PART_Panel");
    private static Border ResizeHandle(SidePeek peek) => Part<Border>(peek, "PART_ResizeHandle");
    private static Button CloseButton(SidePeek peek) => Part<Button>(peek, "PART_Close");
    private static Control StatusPanel(SidePeek peek) => Part<Control>(peek, "PART_StatusPanel");
    private static Control HeaderActions(SidePeek peek) => Part<Control>(peek, "PART_HeaderActions");

    private static T Part<T>(SidePeek peek, string name) where T : Control =>
        peek.GetVisualDescendants().OfType<T>().Single(part => part.Name == name);

    private static IBrush Brush(Control control, string key)
    {
        Assert.True(control.TryFindResource(key, control.ActualThemeVariant, out var resource), key);
        return Assert.IsAssignableFrom<IBrush>(resource);
    }

    private static void WithPeek(SidePeek peek, Action<Window> verify, bool dark = false)
    {
        var window = new Window
        {
            Width = 900,
            Height = 600,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
        };
        var controls = Assert.IsType<ResourceDictionary>(
            AvaloniaXamlLoader.Load(new Uri(ThemeDirectory, "Controls.axaml")));
        window.Resources.MergedDictionaries.Add(controls);
        window.Content = new Grid { Children = { new TextBox(), peek } };
        try
        {
            window.Show();
            window.UpdateLayout();
            verify(window);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Lets the slide-out delay elapse while keeping the dispatcher pumping on this thread.</summary>
    private static void PumpFor(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
