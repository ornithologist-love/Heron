using Avalonia.Controls;
using Avalonia.Media;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Secondary hide-on-close settings window with a self-drawn title bar matching <see cref="ShellWindow" />.
///     Closing hides the window until <see cref="CloseForExit" /> is called or the host exit predicate returns true.
/// </summary>
public class ShellSettingsWindow : ShellToolWindow
{
    public ShellSettingsWindow(
        string windowTitle = "设置",
        string headerTitle = "设置",
        Control? body = null,
        Func<bool>? isExiting = null,
        IImage? titleIcon = null,
        WindowIcon? windowIcon = null) : base(isExiting ?? (static () => false))
    {
        Title = windowTitle;
        Width = 900;
        Height = 700;
        MinWidth = 760;
        MinHeight = 560;
        HeaderTitle = headerTitle;
        if (windowIcon != null) Icon = windowIcon;
        if (titleIcon != null) TitleIcon = titleIcon;
        Body = body;
    }

    public void SetBody(Control? body) => Body = body;

    public override void CloseForExit()
    {
        base.CloseForExit();
        DataContext = null;
        ReleaseContent();
    }
}
