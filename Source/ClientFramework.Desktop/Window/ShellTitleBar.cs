using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Heron.ClientFramework.Shell;

/// <summary>Caption shared by tool windows. The OS title can include additional product context.</summary>
internal sealed class ShellTitleBar : Border
{
    private readonly Image _icon = new()
    {
        Width = ShellWindowChrome.ToolIconSize, Height = ShellWindowChrome.ToolIconSize,
        Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };
    private readonly TextBlock _label = new()
    {
        FontWeight = FontWeight.SemiBold,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };

    internal ShellTitleBar(ShellToolWindow window, ShellWindowChrome chrome)
    {
        this.Bind(BackgroundProperty, new DynamicResourceExtension("NavBgBrush"));
        this.Bind(BorderBrushProperty, new DynamicResourceExtension("BrandDividerBrush"));
        BorderThickness = chrome.ToolDivider;
        chrome.ConfigureToolTitle(_label);
        Grid.SetColumn(_label, 1);
        var row = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), ColumnSpacing = 8,
            Children = { _icon, _label },
        };
        Child = row;
        chrome.Apply(window, this, row, secondary: true);
        Update(window);
    }

    internal void Update(ShellToolWindow window)
    {
        _label.Text = window.HeaderTitle ?? window.Title;
        _icon.Source = window.TitleIcon;
        _icon.IsVisible = window.TitleIcon != null;
    }
}
