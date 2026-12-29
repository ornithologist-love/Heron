using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Heron.ClientFramework.PluginSupport;

internal sealed class PluginActionPage
{
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly StackPanel rows = new() { Spacing = 12 };
    public ScrollViewer View { get; }

    public PluginActionPage(string name, Bitmap logo)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        heading.Children.Add(new Image { Width = 48, Height = 48, Source = logo });
        heading.Children.Add(new TextBlock
        {
            Text = name, FontSize = 24, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center
        });
        var body = new StackPanel { Spacing = 24, MaxWidth = 620, Margin = new Thickness(32, 46) };
        body.Children.Add(heading);
        body.Children.Add(status);
        body.Children.Add(rows);
        View = new ScrollViewer { Content = body };
    }

    public void Row(string label, string description, string action, Func<Task> run, Control? input = null)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 18, RowSpacing = 10 };
        var info = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, FontSize = 15 });
        info.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Opacity = .73 });
        row.Children.Add(info);
        var button = new Button
        {
            Content = action, MinWidth = 106, MinHeight = 34,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("contentButton");
        button.Classes.Add(rows.Children.Count == 0 ? "buttonPrimary" : "buttonSecondary");
        button.Classes.Add("buttonMedium");
        async Task ExecuteAsync()
        {
            if (!button.IsEnabled) return;
            status.IsVisible = false;
            button.IsEnabled = false;
            try { await run(); }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                status.Text = error.Message;
                status.IsVisible = true;
                View.ScrollToHome();
            }
            finally { button.IsEnabled = true; }
        }
        button.Click += async (_, _) => await ExecuteAsync();
        if (input != null)
        {
            row.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetColumnSpan(info, 2);
            Grid.SetRow(input, 1);
            Grid.SetRow(button, 1);
            row.Children.Add(input);
            input.KeyDown += async (_, args) =>
            {
                if (args.Key != Avalonia.Input.Key.Enter) return;
                args.Handled = true;
                await ExecuteAsync();
            };
        }
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        rows.Children.Add(new Border
        {
            Child = row, Padding = new Thickness(18, 15), CornerRadius = new CornerRadius(10),
            BorderBrush = new SolidColorBrush(Color.FromArgb(66, 128, 132, 142)), BorderThickness = new Thickness(1)
        });
    }
}
