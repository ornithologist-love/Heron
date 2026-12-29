using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Media;
using FluentIcons.Avalonia;
using Heron.ClientControls.Tabs;
using Heron.ClientFramework.AI;
using FluentIcons.Common;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class AIDockTabStripTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void ProviderChangeReplacesTheSameTabsIconAndClearsItForAnUnknownProvider()
    {
        HeadlessAppSupport.EnsureInitialized();
        var pane = new AIDockPaneView("sample");
        var tab = new AIDockPaneTab("a", "Sample", new Border(), _ => { }, Icon.Chat, Provider: "codex");
        pane.SyncTabs([tab], tab.Id);
        var window = new Window { Content = pane, Width = 400, Height = 150 };
        window.Show();
        try
        {
            var button = Assert.Single(pane.Strip.Tabs).SelectButton;
            IImageBrushSource? Logo() => Assert.IsType<ImageBrush>(
                Assert.Single(button.GetVisualDescendants().OfType<Border>(), b => b.OpacityMask != null).OpacityMask).Source;
            window.UpdateLayout();
            var first = Logo();
            Assert.NotNull(first);
            pane.UpdateTabHeader(tab with { Provider = "cursor" });
            window.UpdateLayout();
            var second = Logo();
            Assert.NotNull(second);
            Assert.NotSame(first, second);
            pane.UpdateTabHeader(tab with { Provider = "unknown" });
            window.UpdateLayout();
            Assert.DoesNotContain(button.GetVisualDescendants().OfType<Border>(), b => b.OpacityMask != null);
            Assert.Equal(Icon.Chat, Assert.Single(button.GetVisualDescendants().OfType<FluentIcon>()).Icon);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void AddButtonFollowsTheLastTabUntilTheStripFillsThePane()
    {
        HeadlessAppSupport.EnsureInitialized();
        var pane = new AIDockPaneView("pane");
        var tabs = Enumerable.Range(0, 9).Select(i => new AIDockPaneTab($"tab-{i}", $"Tab {i}", new Border(), _ => { }, Icon.Document)).ToArray();
        var window = new Window { Content = pane, Width = 600, Height = 200 };
        pane.SyncTabs(tabs[..2], tabs[0].Id);
        window.Show();
        try
        {
            window.UpdateLayout();
            var x = pane.AddButton.TranslatePoint(default, pane)!.Value.X;
            Assert.InRange(x, 320, 324);
            pane.SyncTabs(tabs, tabs[0].Id);
            window.UpdateLayout();
            var right = pane.AddButton.TranslatePoint(new Point(pane.AddButton.Bounds.Width, 0), pane)!.Value.X;
            Assert.InRange(right, pane.Bounds.Width - 1, pane.Bounds.Width + 1);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void CompressionPrioritizesActiveTabAndKeepsMinimumWidthsForOverflow()
    {
        HeadlessAppSupport.EnsureInitialized();
        var strip = new WorkspaceHeaderTabStrip { CompressTabs = true, Width = 260 };
        var icons = Enumerable.Range(0, 5).Select(_ => new Border { Width = 16, Height = 16 }).ToArray();
        var tabs = Enumerable.Range(0, 5).Select(i => new WorkspaceHeaderTab($"long-filename-{i}.markdown", Icon.Document,
            closeHint: "Close", identity: icons[i], adaptive: true)).ToArray();
        foreach (var tab in tabs) strip.Add(tab);
        strip.SelectedTab = tabs[2];
        var window = new Window { Content = strip, Width = 640, Height = 200 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Equal(88, tabs[2].Bounds.Width);
            Assert.True(tabs[2].CloseButton!.IsVisible);
            Assert.Equal(16, icons[2].Bounds.Width);
            var iconLeft = icons[2].TranslatePoint(default, tabs[2])!.Value.X;
            Assert.InRange(iconLeft, 6, 11);
            Assert.All(tabs.Where(t => t != tabs[2]), t => Assert.InRange(t.Bounds.Width, 40, 42));
            Assert.InRange(tabs[^1].Bounds.Right, 259, 261);
            Assert.True(strip.HasCompressedTabs);
            Assert.False(strip.HasTabOverflow);
            strip.Width = 210;
            window.UpdateLayout();
            Assert.Equal(74, tabs[2].Bounds.Width);
            Assert.False(strip.HasTabOverflow);
            strip.Width = 170;
            strip.SelectedTab = tabs[0];
            window.UpdateLayout();
            Assert.Equal(64, tabs[0].Bounds.Width);
            Assert.All(tabs.Skip(1), t => Assert.Equal(32, t.Bounds.Width));
            Assert.True(strip.HasTabOverflow);
            Assert.True(tabs[^1].Bounds.Right > strip.Bounds.Width);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void PressingACompressedTabKeepsHeaderGeometryUntilRelease()
    {
        HeadlessAppSupport.EnsureInitialized();
        var strip = new WorkspaceHeaderTabStrip { CompressTabs = true, AllowReorder = true, Width = 170 };
        var tabs = Enumerable.Range(0, 4).Select(i => new WorkspaceHeaderTab($"filename-{i}.md", Icon.Document,
            closeHint: "Close", adaptive: true)).ToArray();
        foreach (var tab in tabs) strip.Add(tab);
        strip.SelectedTab = tabs[0];
        var window = new Window { Content = strip, Width = 500, Height = 200 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var bounds = tabs.Select(tab => tab.Bounds).ToArray();
            var press = tabs[1].SelectButton.TranslatePoint(new Point(12, 10), window)!.Value;
            window.MouseDown(press, MouseButton.Left);
            window.UpdateLayout();
            Assert.Same(tabs[1], strip.SelectedTab);
            Assert.Equal(bounds, tabs.Select(tab => tab.Bounds));
            window.MouseUp(press, MouseButton.Left);
            window.UpdateLayout();
            Assert.True(tabs[1].Bounds.Width > tabs[0].Bounds.Width);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void SplitAndCollapseKeepTheSurvivingPaneMounted()
    {
        HeadlessAppSupport.EnsureInitialized();
        var tree = new DockTree();
        tree.OpenTab("conversation");
        tree.OpenTab("files");
        var layout = new DockLayoutPanel();
        var retained = new TestPane();
        var original = tree.FindLeafWithTab("conversation")!.Id;
        Control Create(DockLeaf leaf) => leaf.Id == original ? retained : new Border();
        void Sync()
        {
            layout.RemoveObsoletePanes(tree.AllLeaves().Select(leaf => leaf.Id).ToHashSet());
            layout.SetLayout(tree.Root, Create);
        }
        Sync();
        var window = new Window { Content = layout, Width = 500, Height = 360 };
        var detachments = 0;
        retained.DetachedFromVisualTree += (_, _) => detachments++;
        window.Show();
        try
        {
            tree.MoveTab("files", original, DockDropZone.Right);
            Sync();
            window.UpdateLayout();
            Assert.True(retained.Bounds.Width < layout.Bounds.Width);
            Assert.InRange(Math.Abs(retained.MeasuredWidth - retained.Bounds.Width), 0, 1);
            tree.CloseTab("files");
            Sync();
            window.UpdateLayout();
            Assert.Equal(layout.Bounds.Width, retained.Bounds.Width);
            Assert.Equal(0, detachments);
        }
        finally { window.Close(); }
    }

    private sealed class TestPane : Border
    {
        public double MeasuredWidth { get; private set; }
        protected override Size MeasureOverride(Size availableSize)
        {
            MeasuredWidth = availableSize.Width;
            return base.MeasureOverride(availableSize);
        }
    }

    [Fact]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void PreviewUsesTheOffsetPanesOwnBoundsAndLeavesRoomForTheSplitter()
    {
        HeadlessAppSupport.EnsureInitialized();
        var overlay = new DockDropOverlay();
        var pane = new Panel { Children = { overlay }, Width = 320, Height = 200 };
        var canvas = new Canvas { Children = { pane } };
        Canvas.SetLeft(pane, 60);
        Canvas.SetTop(pane, 50);
        var window = new Window { Content = canvas, Width = 600, Height = 400, UseLayoutRounding = false };
        window.Show();
        try
        {
            overlay.ShowZone(DockDropZone.Right);
            window.UpdateLayout();
            var preview = Assert.Single(overlay.Children);
            var paneOrigin = pane.TranslatePoint(default, canvas)!.Value;
            var previewOrigin = preview.TranslatePoint(default, canvas)!.Value;
            Assert.Equal(paneOrigin.Y, previewOrigin.Y);
            Assert.Equal(paneOrigin.X + pane.Bounds.Width, previewOrigin.X + preview.Bounds.Width);
            Assert.Equal(pane.Bounds.Width, 2 * preview.Bounds.Width + DockDropOverlay.SplitterSize);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Anchor("Docs/client-controls.md#workspace-tabs")]
    public void VerticalDragOnlyDeliversADropWhenDockingIsEnabled(bool enableDocking)
    {
        HeadlessAppSupport.EnsureInitialized();
        var strip = enableDocking ? new WorkspaceHeaderTabStrip { AllowDocking = true } : new WorkspaceHeaderTabStrip();
        var conversation = new WorkspaceHeaderTab("Conversation", Icon.Chat, closeHint: "Close");
        strip.Add(conversation);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { strip } };
        var window = new Window { Content = layout, Width = 400, Height = 300 };
        var drops = new List<(WorkspaceHeaderTab Tab, Point Point)>();
        strip.TabDragCompleted += (tab, point) => drops.Add((tab, point));
        window.Show();
        try
        {
            window.UpdateLayout();
            var button = conversation.SelectButton;
            var press = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            var drop = new Point(press.X, press.Y + strip.Bounds.Height + 20);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(drop);
            window.MouseUp(drop, MouseButton.Left);

            if (!enableDocking)
            {
                Assert.Empty(drops);
                return;
            }
            var result = Assert.Single(drops);
            Assert.Same(conversation, result.Tab);
            Assert.False(new Rect(strip.Bounds.Size).Contains(result.Point));
        }
        finally { window.Close(); }
    }
}
