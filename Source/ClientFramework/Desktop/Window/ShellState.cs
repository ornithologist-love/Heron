using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentIcons.Common;
using Heron.ClientFramework.Infrastructure;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     View state of the shell window: sidebar expansion and theme choice.
/// </summary>
public sealed partial class ShellState : ObservableObject, IDisposable
{
    public const double ExpandedSidebarWidth = 184;
    public const double CollapsedSidebarWidth = 60;

    private readonly Action<bool>? _persistPinned;

    /// <param name="text">Labels for the shell's own controls.</param>
    /// <param name="pinned">Initial pin state, usually read from the host's settings.</param>
    /// <param name="persistPinned">Called after the user changes the pin; null keeps it in memory.</param>
    public ShellState(ShellText? text = null, bool pinned = true, Action<bool>? persistPinned = null)
    {
        Text = text ?? new ShellText();
        _isSidebarPinnedExpanded = pinned;
        _persistPinned = persistPinned;
        ThemeService.ThemeChanged += OnThemeChanged;
    }

    public ShellText Text { get; }

    [ObservableProperty] private bool _isSidebarPinnedExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNavigationVisible))]
    [NotifyPropertyChangedFor(nameof(NavigationChevron))]
    private bool _isNavigationExpanded = true;

    public bool HasNavigationGroup => IsSidebarExpanded && !string.IsNullOrEmpty(Text.NavigationGroupTitle);
    public bool IsNavigationVisible => !HasNavigationGroup || IsNavigationExpanded;
    public Icon NavigationChevron => IsNavigationExpanded ? Icon.ChevronDown : Icon.ChevronRight;

    [RelayCommand]
    private void ToggleNavigation() => IsNavigationExpanded = !IsNavigationExpanded;

    public bool IsSidebarExpanded => IsSidebarPinnedExpanded;
    public double ExpandedWidth { get; init; } = ExpandedSidebarWidth;
    public double SidebarWidth => IsSidebarExpanded ? ExpandedWidth : CollapsedSidebarWidth;
    public double SidebarTextOpacity => IsSidebarExpanded ? 1 : 0;

    public Thickness SidebarContentMargin => new(SidebarWidth, 0, 0, 0);
    public string SidebarPinToolTip => IsSidebarPinnedExpanded ? Text.UnpinSidebar : Text.PinSidebar;

    /// <summary>The user's choice: <c>system</c>, <c>light</c> or <c>dark</c>.</summary>
    public string ThemeMode => ThemeService.Mode;
    public bool IsDarkTheme => ThemeService.Current == "dark";
    public string ThemeText => ThemeMode == "system" ? Text.ThemeSystem : IsDarkTheme ? Text.ThemeDark : Text.ThemeLight;
    public Icon ThemeIcon => IsDarkTheme ? Icon.WeatherMoon : Icon.WeatherSunny;

    [RelayCommand]
    private void ToggleSidebarPinned()
    {
        IsSidebarPinnedExpanded = !IsSidebarPinnedExpanded;
        _persistPinned?.Invoke(IsSidebarPinnedExpanded);
    }

    /// <summary>Applies and persists a theme mode through <see cref="ThemeService"/>.</summary>
    [RelayCommand]
    public void SelectTheme(string mode) => ThemeService.Set(mode, persist: true);

    partial void OnIsSidebarPinnedExpandedChanged(bool value) => NotifySidebar();

    private void NotifySidebar()
    {
        OnPropertyChanged(nameof(IsSidebarExpanded));
        OnPropertyChanged(nameof(HasNavigationGroup));
        OnPropertyChanged(nameof(IsNavigationVisible));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(SidebarTextOpacity));
        OnPropertyChanged(nameof(SidebarContentMargin));
        OnPropertyChanged(nameof(SidebarPinToolTip));
    }

    private void OnThemeChanged(string theme)
    {
        OnPropertyChanged(nameof(ThemeMode));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeText));
        OnPropertyChanged(nameof(ThemeIcon));
    }

#if DEBUG
    internal void RefreshBindings() => OnPropertyChanged(string.Empty);
#endif

    public void Dispose() => ThemeService.ThemeChanged -= OnThemeChanged;
}
