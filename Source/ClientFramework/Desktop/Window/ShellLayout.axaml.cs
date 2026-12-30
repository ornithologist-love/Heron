using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls.Chrome;

namespace Heron.ClientFramework.Shell;

/// <summary>Visual tree of <see cref="ShellWindow"/>; the window owns the slots and the state.</summary>
public sealed partial class ShellLayout : UserControl
{
    public static Avalonia.Media.ImageBrush PanelLeftMask { get; } = LoadPanelLeft();

    private static Avalonia.Media.ImageBrush LoadPanelLeft()
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Heron.ClientFramework.Infrastructure/Assets/PanelLeft.png"));
        return new Avalonia.Media.ImageBrush(new Avalonia.Media.Imaging.Bitmap(stream));
    }

    private readonly ShellWindow _window;
    private readonly ThemeModeFlyout _themeMenu = new();

    public ShellLayout() : this(new ShellWindow()) { }

    internal ShellLayout(ShellWindow window)
    {
        _window = window;
        InitializeComponent();
        SidebarPanel.Attach(window);
        SidebarPanel.NavigationList.PropertyChanged += ItemsChanged;
        LeftStatusList.PropertyChanged += ItemsChanged;
        StatusList.PropertyChanged += ItemsChanged;
        ThemeButton.Flyout = _themeMenu;
        _themeMenu.ModeSelected += (_, mode) => _window.State.SelectTheme(mode);
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == ShellWindow.StateProperty) AttachState();
            if (e.Property == ShellWindow.SidebarHeaderProperty ||
                e.Property == ShellWindow.SidebarContentProperty || e.Property == ShellWindow.SidebarActionProperty ||
                e.Property == ShellWindow.UserProperty || e.Property == ShellWindow.FooterContentProperty ||
                e.Property == ShellWindow.FooterTrailingContentProperty) UpdateChrome();
        };
        AttachState();
        if (OperatingSystem.IsMacOS()) UseMacTitleBar();
    }

    internal Control UserChipAnchor => SidebarPanel.UserChipAnchor;
    internal Popup UserMenu => SidebarPanel.UserMenu;
    internal void RemoveCachedPage(object page) => NativePageHost.RemovePage(page);
    internal void ClearCachedPages() => NativePageHost.Clear();
    internal int ReleaseHiddenPages(object? protectedPage) => NativePageHost.ReleaseHiddenPages(protectedPage);
    internal void ConfigureNativePageCache(int capacity, TimeSpan timeout)
    {
        NativePageHost.CacheCapacity = capacity;
        NativePageHost.IdleTimeout = timeout;
    }

    internal void ObservePageReadiness()
    {
        _window.PropertyChanged += (_, change) =>
        {
            if (change.Property != ShellWindow.SelectedNavigationItemProperty ||
                _window.SelectedNavigationItem is not NavigationItemViewModel item) return;
            Avalonia.Automation.AutomationProperties.SetItemStatus(PinButton, "");
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_window.SelectedNavigationItem, item)) return;
                var kind = _window.PageContent == null ? "mounted" : NativePageHost.LastActivationWasWarm ? "warm" : "cold";
                Avalonia.Automation.AutomationProperties.SetItemStatus(PinButton, $"{item.PageKey}|{kind}");
            }, DispatcherPriority.Loaded);
        };
    }

    private ShellState? _attached;
    private void ItemsChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ItemsControl.ItemCountProperty) UpdateChrome();
    }

    private void UpdateChrome()
    {
        var sidebar = SidebarPanel.NavigationList.ItemCount > 0 || _window.SidebarHeader != null ||
                      _window.SidebarContent != null || _window.SidebarAction != null || _window.User != null;
        SidebarPanel.IsVisible = PinButton.IsVisible = sidebar;
        Brand.IsVisible = !sidebar || _window.State.IsSidebarExpanded;
        PageSurface.Margin = sidebar ? _window.State.SidebarContentMargin : default;
        Footer.IsVisible = _window.FooterContent != null || _window.FooterTrailingContent != null ||
                           StatusList.ItemCount > 0 || LeftStatusList.ItemCount > 0;
    }

    private void AttachState()
    {
        var state = _window.State;
        if (ReferenceEquals(_attached, state)) return;
        DetachState();
        _attached = state;
        _attached.PropertyChanged += StateChanged;
        _themeMenu.SystemLabel = _attached.Text.ThemeSystem;
        _themeMenu.LightLabel = _attached.Text.ThemeLight;
        _themeMenu.DarkLabel = _attached.Text.ThemeDark;
        _themeMenu.Mode = _attached.ThemeMode;
        Avalonia.Automation.AutomationProperties.SetName(ThemeButton, _attached.Text.ThemeMenuName);
        SidebarPanel.AttachState();
        UpdateChrome();
    }

    internal void DetachState()
    {
        if (_attached == null) return;
        SidebarPanel.DetachState();
        _attached.PropertyChanged -= StateChanged;
        _attached = null;
    }

    private void StateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellState.ThemeMode)) _themeMenu.Mode = _window.State.ThemeMode;
        if (e.PropertyName == nameof(ShellState.IsSidebarPinnedExpanded) && !_window.State.IsSidebarPinnedExpanded) SidebarPanel.ResetDrag();
        if (e.PropertyName is nameof(ShellState.IsSidebarExpanded) or nameof(ShellState.SidebarContentMargin)) UpdateChrome();
    }

    private void UseMacTitleBar()
    {
        // Native traffic lights stay in this row; reserve their area on the left instead of the right.
        TitleBarContent.Margin = new Thickness(88, 0, 8, 0);
        TitleBarContent.Background = Avalonia.Media.Brushes.Transparent;
        WindowDecorationProperties.SetElementRole(TitleBarContent, WindowDecorationsElementRole.TitleBar);
        TitleBarContent.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            foreach (var button in TitleBarContent.GetVisualDescendants().OfType<Button>())
                WindowDecorationProperties.SetElementRole(button, WindowDecorationsElementRole.User);
        });
    }

}
