using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Heron.ClientControls.Buttons;

namespace Heron.ClientControls.Gallery.Pages;

public sealed partial class IconButtonPage : UserControl
{
    private int _clicks;

    public IconButtonPage()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateShadows();
        ActualThemeVariantChanged += (_, _) => UpdateShadows();
    }

    private void UpdateShadows()
    {
        SetShadow(ElevatedShadow, "FgDefaultBrush", 0x22, 6, 16, 0);
        SetShadow(AccentShadow, "AccentBrush", 0x29, 6, 16, 0);
        SetShadow(SuccessGlow, "SuccessIconBrush", 0x55, 0, 14, 2);
        SetShadow(RunningLight, "SuccessIconBrush", 0x66, 0, 10, 2);
        SetShadow(QueuedLight, "WarningIconBrush", 0x66, 0, 10, 2);
        SetShadow(ErrorLight, "DangerIconBrush", 0x66, 0, 10, 2);
    }

    private void SetShadow(IconButton button, string brushKey, byte opacity, double offsetY, double blur, double spread)
    {
        if (!this.TryFindResource(brushKey, ActualThemeVariant, out var resource) || resource is not ISolidColorBrush brush)
            return;

        var color = brush.Color;
        button.Shadow = new BoxShadows(new BoxShadow
        {
            OffsetY = offsetY,
            Blur = blur,
            Spread = spread,
            Color = Color.FromArgb(opacity, color.R, color.G, color.B)
        });
    }

    private void OnCounterClick(object? sender, RoutedEventArgs e) =>
        CounterText.Text = $"已点击 {++_clicks} 次";
}
