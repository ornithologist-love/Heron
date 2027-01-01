using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Heron.ClientFramework.Shell;

public partial class ShellWindow
{
    internal static Grid CreateSecondaryLayout<T>(T window, string title, Control body, IImage? titleIcon) where T : Window
    {
        var root = new Grid { RowDefinitions = RowDefinitions.Parse("40,*") };
        root.Bind(Layoutable.MarginProperty, window.GetObservable(OffScreenMarginProperty));
        root.Children.Add(CreateHeader(title, titleIcon));
        Grid.SetRow(body, 1);
        root.Children.Add(body);
#if DEBUG
        // Preserve the live settings editor or diagnostics subscription while the title bar changes.
        Heron.ClientControls.ViewHotReload.Observe(window,
            () => root.Children[0] = CreateHeader(title, titleIcon), typeof(ShellWindow), typeof(T));
#endif
        return root;
    }

    private static Border CreateHeader(string title, IImage? titleIcon)
    {
        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1) };
        header.Bind(Border.BackgroundProperty, new DynamicResourceExtension("NavBgBrush"));
        header.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BrandDividerBrush"));
        Win32Properties.SetNonClientHitTestResult(header, Win32Properties.Win32HitTestValue.Caption);

        var headerRow = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(12, 0, 150, 0),
        };
        if (titleIcon != null)
        {
            var icon = new Image
            {
                Source = titleIcon,
                Width = 20,
                Height = 20,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(icon, 0);
            headerRow.Children.Add(icon);
        }

        var titleText = new TextBlock
        {
            Text = title,
            Classes = { "textBody" },
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(titleText, 1);
        headerRow.Children.Add(titleText);

        header.Child = headerRow;
        return header;
    }
}
