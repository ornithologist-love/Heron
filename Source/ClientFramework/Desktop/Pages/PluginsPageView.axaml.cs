using Avalonia.Controls;

namespace Heron.ClientFramework.Shell;

public partial class PluginsPageView : UserControl
{
    public PluginsPageView()
    {
        InitializeComponent();
#if DEBUG
        InitializeComponentState();
#endif
    }

#if DEBUG
    private ContentControl? _toolbar, _intro;

    private void InitializeComponentState()
    {
        // Move host-owned slots, leaving the default header to the new markup.
        if (_toolbar?.Content is Control toolbar)
        {
            _toolbar.Content = null;
            Toolbar.Content = toolbar;
        }
        if (_customHeader && _intro != null)
        {
            var header = _intro.Content;
            _intro.Content = null;
            Intro.Content = header;
        }
        (_toolbar, _intro) = (Toolbar, Intro);
    }

    private bool _customHeader;
#endif

    public Control? ToolbarContent
    {
        get => Toolbar.Content as Control;
        set => Toolbar.Content = value;
    }

    public Control? HeaderContent
    {
        get => Intro.Content as Control;
        set
        {
#if DEBUG
            _customHeader = true;
#endif
            Intro.Content = value;
        }
    }
}
