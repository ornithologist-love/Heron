using Heron.ClientControls.Localization;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Text the shell shows on its own controls. Defaults are neutral; a host overrides labels such as its
///     theme names without changing the shell.
/// </summary>
public sealed record ShellText
{
    public string ThemeSystem { get; init; } = ControlText.Catalog["theme.system"];
    public string ThemeLight { get; init; } = ControlText.Catalog["theme.light"];
    public string ThemeDark { get; init; } = ControlText.Catalog["theme.dark"];
    public string ThemeMenuName { get; init; } = ControlText.Catalog["shell.themeMenu"];
    public string PinSidebar { get; init; } = ControlText.Catalog["shell.pinSidebar"];
    public string UnpinSidebar { get; init; } = ControlText.Catalog["shell.unpinSidebar"];
    public string? NavigationGroupTitle { get; init; }
    public string NavigationReorderHint { get; init; } = ControlText.Catalog["shell.reorderHint"];
}
