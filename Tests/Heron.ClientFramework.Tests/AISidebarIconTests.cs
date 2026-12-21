using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HeronAI.Facade;
using HeronAI.Sidebar;
using Xunit;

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
}
