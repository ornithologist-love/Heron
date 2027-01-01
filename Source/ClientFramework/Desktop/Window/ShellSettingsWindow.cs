using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Secondary settings window with a 40px self-drawn title bar matching <see cref="ShellWindow" />.
///     Closing destroys the render target. Hosts must create a new window on reopen.
/// </summary>
public class ShellSettingsWindow : Window
{
    private readonly ContentControl _bodyHost = new();

    public ShellSettingsWindow(
        string windowTitle = "设置",
        string headerTitle = "设置",
        Control? body = null,
        Func<bool>? isExiting = null,
        IImage? titleIcon = null,
        WindowIcon? windowIcon = null)
    {
        // Keep the original constructor signature for desktop consumers compiled against it.
        Title = windowTitle;
        Width = 900;
        Height = 700;
        MinWidth = 760;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Icon = windowIcon ?? ShellBranding.WindowIcon;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgAppBrush"));
        ExtendClientAreaToDecorationsHint = true;
        WindowDecorations = WindowDecorations.Full;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorationsTheme = ShellWindow.CreateDecorationsTheme();

        _bodyHost.Content = body;
        Content = ShellWindow.CreateSecondaryLayout(this, headerTitle, _bodyHost, titleIcon ?? ShellBranding.TitleIcon);
    }

    public void SetBody(Control? body) => _bodyHost.Content = body;

    public void CloseForExit() => Close();

    protected override void OnClosed(EventArgs e)
    {
        // Drop DataContext subscriptions while the content is still connected logically.
        DataContext = null;
        _bodyHost.Content = null;
        Content = null;
        base.OnClosed(e);
    }
}
