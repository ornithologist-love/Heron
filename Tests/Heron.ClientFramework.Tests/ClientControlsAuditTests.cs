using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Chrome;
using Heron.ClientControls.Dialogs;
using Heron.ClientControls.Notifications;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class ClientControlsAuditTests
{
    private static readonly Uri ThemeDirectory = new("avares://Heron.ClientControls/Themes/");

    [Fact]
    [Anchor("Docs/client-controls.md")]
    public void LightAndDarkTokensHaveTheSameKeysAndResolveTheirBrushes()
    {
        HeadlessAppSupport.EnsureInitialized();
        var tokens = Assert.IsType<ResourceDictionary>(
            AvaloniaXamlLoader.Load(new Uri(ThemeDirectory, "ColorTokens.axaml")));
        var light = Assert.IsType<ResourceDictionary>(tokens.ThemeDictionaries[ThemeVariant.Light]);
        var dark = Assert.IsType<ResourceDictionary>(tokens.ThemeDictionaries[ThemeVariant.Dark]);

        Assert.NotEmpty(light.Keys);
        Assert.Equal(light.Keys.Cast<string>().Order(), dark.Keys.Cast<string>().Order());
        foreach (var key in light.Keys)
        {
            Assert.True(tokens.TryGetResource(key, ThemeVariant.Light, out var lightValue), $"Light: {key}");
            Assert.True(tokens.TryGetResource(key, ThemeVariant.Dark, out var darkValue), $"Dark: {key}");
            if (key.ToString()!.EndsWith("Brush", StringComparison.Ordinal) ||
                lightValue is IBrush || darkValue is IBrush)
            {
                Assert.IsAssignableFrom<IBrush>(lightValue);
                Assert.IsAssignableFrom<IBrush>(darkValue);
            }
        }
    }
}
