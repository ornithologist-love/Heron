using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     ViewModel for a navigation item in the sidebar.
/// </summary>
public class NavigationItemViewModel : ObservableObject
{
    public string Title { get; init; } = "";
    public Icon Icon { get; init; }
    public ImageBrush? IconMask { get; init; }
    public ImageBrush? SelectedIconMask { get; init; }
    public bool HasCustomIcon => IconMask != null;
    public ImageBrush? ActiveIconMask => SelectedIconMask ?? IconMask;
    public string PageKey { get; init; } = "";
    public bool IsListed { get; init; } = true;
    public int Order { get; init; }
}
