using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using HeronAI.Facade;
using HeronAI.Sidebar;
using Xunit;
using VectorPath = Avalonia.Controls.Shapes.Path;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class AISidebarIconTests
{
    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void LocalAgentMarksOccupyTheCenteredIconSlot()
    {
        HeadlessAppSupport.EnsureInitialized();
        // The test never attaches the footer or starts a runtime process.
        var footer = new AIQuotaFooter(new AIProductRuntime(new AIProductOptions(".", ".")));
        foreach (var provider in new[] { "cursor", "agy", "codex" })
        {
            var icon = Assert.IsType<Border>(footer.ProviderIcon(provider));
            var slot = new ContentControl
            {
                Width = 16, Height = 16, Content = icon,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            var window = new Window { Width = 100, Height = 80, Content = slot };
            window.Show();
            try
            {
                window.UpdateLayout();
                Assert.NotNull(icon.OpacityMask);
                Assert.Equal(new Size(16, 16), icon.Bounds.Size);
            }
            finally { window.Close(); }
        }
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void SearchPreservesTheSessionIconKey()
    {
        var sidebar = new AISidebar(_ => Task.CompletedTask, _ => null, (_, _) => throw new NotSupportedException());
        sidebar.ApplyCatalog(JsonSerializer.SerializeToElement(new
        {
            flat = true, limit = 5,
            toolbar = new { kind = "heading", title = "Sessions" },
            sessions = new[] { new { row = new { kind = "session", id = "id", title = "Sample", icon = "cursor" }, title = "Sample", workspace = "Project" } },
            folders = Array.Empty<object>(), cards = Array.Empty<object>(), parents = new { }, labels = new { }
        }));
        sidebar.Search("Sample");
        Assert.Equal("cursor", Assert.Single(sidebar.Rows).Icon);
    }

    [Fact]
    [Anchor("Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期")]
    public void QuotaPopupUsesVectorGlyphsAndDistinctSelectedSegment()
    {
        HeadlessAppSupport.EnsureInitialized();
        var tempRoot = Path.Combine(Path.GetTempPath(), "heron-quota-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var footer = new AIQuotaFooter(new AIProductRuntime(new AIProductOptions(".", tempRoot)));
            var renderPopup = typeof(AIQuotaFooter).GetMethod("RenderPopup", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var frameField = typeof(AIQuotaFooter).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var popupField = typeof(AIQuotaFooter).GetField("_popup", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var frame = (Border)frameField.GetValue(footer)!;
            var popup = (Popup)popupField.GetValue(footer)!;
            popup.Child = null;

            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                var window = new Window { Width = 440, Height = 560, RequestedThemeVariant = variant, Content = frame };
                window.Show();
                try
                {
                    renderPopup.Invoke(footer, null);
                    window.UpdateLayout();

                    var texts = frame.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                    Assert.DoesNotContain(texts, t => t != null && (t.Contains('↻') || t.Contains('⇅') || t.Contains('‹') || t.Contains('›') || t.Contains('▴') || t.Contains('▾')));

                    var buttons = frame.GetVisualDescendants().OfType<Button>().ToArray();
                    var refresh = Assert.Single(buttons, b => ToolTip.GetTip(b)?.ToString() == "刷新所有渠道额度");
                    Assert.Single(refresh.GetVisualDescendants().OfType<VectorPath>());
                    Assert.Equal(Brushes.Transparent, Assert.Single(refresh.GetVisualDescendants().OfType<ContentPresenter>()).Background);

                    var toggle = Assert.Single(buttons, b => ToolTip.GetTip(b)?.ToString() == "切换「已用」与「剩余」显示");
                    Assert.Single(toggle.GetVisualDescendants().OfType<VectorPath>());
                    Assert.Equal(Brushes.Transparent, Assert.Single(toggle.GetVisualDescendants().OfType<ContentPresenter>()).Background);

                    var detailed = Assert.Single(buttons, b => Equals(b.Content, "详细"));
                    var compact = Assert.Single(buttons, b => Equals(b.Content, "精简"));
                    var detailedPresenter = Assert.Single(detailed.GetVisualDescendants().OfType<ContentPresenter>());
                    var compactPresenter = Assert.Single(compact.GetVisualDescendants().OfType<ContentPresenter>());
                    Assert.Contains("selected", detailed.Classes);
                    Assert.DoesNotContain("selected", compact.Classes);
                    Assert.NotEqual(Brushes.Transparent, detailedPresenter.Background);
                    Assert.Equal(Brushes.Transparent, compactPresenter.Background);

                    compact.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                    Assert.DoesNotContain("selected", detailed.Classes);
                    Assert.Contains("selected", compact.Classes);
                    Assert.Equal(Brushes.Transparent, detailedPresenter.Background);
                    Assert.NotEqual(Brushes.Transparent, compactPresenter.Background);

                    detailed.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                }
                finally
                {
                    window.Content = null;
                    window.Close();
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
