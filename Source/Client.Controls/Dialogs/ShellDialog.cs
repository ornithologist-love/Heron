using Avalonia.Controls;
using Heron.ClientControls.Chrome;

namespace Heron.ClientControls.Dialogs;

/// <summary>Owner-centered native dialog. The caller controls modality, sizing and results.</summary>
public class ShellDialog : ShellWindowBase
{
    public ShellDialog()
    {
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.Full;
    }
}
