using Avalonia.Controls;

namespace Heron.ClientControls.Chrome;

/// <summary>
/// Native window foundation for both the desktop shell and controls that must not
/// depend on the desktop host. Derived windows retain the platform Window theme.
/// </summary>
public class ShellWindowBase : Window
{
    protected override Type StyleKeyOverride => typeof(Window);
}
