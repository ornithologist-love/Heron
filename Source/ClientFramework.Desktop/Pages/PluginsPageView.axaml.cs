using Avalonia.Controls;

namespace Heron.ClientFramework.Shell;

public partial class PluginsPageView : UserControl
{
    public PluginsPageView() => InitializeComponent();

    public Control? ToolbarContent
    {
        get => Toolbar.Content as Control;
        set => Toolbar.Content = value;
    }

    public Control? HeaderContent
    {
        get => Intro.Content as Control;
        set => Intro.Content = value;
    }
}
