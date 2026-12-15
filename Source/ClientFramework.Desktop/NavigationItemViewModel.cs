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
    public Geometry? IconGeometry { get; init; }
    public Geometry? SelectedIconGeometry { get; init; }
    public bool HasCustomIcon => IconGeometry != null;
    public Geometry? ActiveIconGeometry => SelectedIconGeometry ?? IconGeometry;
    public string PageKey { get; init; } = "";
    public int Order { get; init; }
}
