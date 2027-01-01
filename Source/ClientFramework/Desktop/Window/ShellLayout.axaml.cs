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
        _themeMenu.ModeSelected += (_, mode) => _window.State.SelectTheme(mode);
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == ShellWindow.StateProperty) AttachState();
            if (e.Property == ShellWindow.SidebarHeaderProperty ||
                e.Property == ShellWindow.SidebarContentProperty || e.Property == ShellWindow.SidebarActionProperty ||
                e.Property == ShellWindow.UserProperty || e.Property == ShellWindow.FooterContentProperty ||
                e.Property == ShellWindow.FooterTrailingContentProperty) UpdateChrome();
        };
        InitializeComponentState();
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, RefreshChrome,
            typeof(ShellState), typeof(ShellWindow), typeof(ShellSidecar), typeof(ShellThemeMenuItem));
#endif
    }

#if DEBUG
    private Action? _detachMarkup;
    private (int Capacity, TimeSpan Timeout)? _cachePolicy;
    private (Control Content, double? Width)? _savedPanel;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ContentProperty && _detachMarkup != null)
        {
            _detachMarkup();
            _detachMarkup = null;
        }
        base.OnPropertyChanged(change);
    }
#endif

    private void InitializeComponentState()
    {
        SidebarPanel.Attach(_window, ItemsChanged);
        LeftStatusList.PropertyChanged += ItemsChanged;
        StatusList.PropertyChanged += ItemsChanged;
        ThemeButton.Flyout = _themeMenu;
        AttachState();
        if (OperatingSystem.IsMacOS()) UseMacTitleBar();
#if DEBUG
        if (_cachePolicy is { } policy) ConfigureNativePageCache(policy.Capacity, policy.Timeout);
        if (_savedPanel is { } saved)
        {
            _savedPanel = null;
            SideHost.Child = saved.Content;
            if (saved.Width is { } width) ShowPanel(width);
        }
        // Capture the current controls: generated name fields point at the next tree during reload.
        var side = SideHost;
        var workspace = WorkspaceColumns;
        var sidebar = SidebarPanel;
        var deck = NativePageHost;
        var left = LeftStatusList;
        var right = StatusList;
        var button = ThemeButton;
        _detachMarkup = () =>
        {
            // A hidden panel is still mounted. Move it without opening or resizing the window.
            if (side.Child is { } content)
            {
                var column = workspace.ColumnDefinitions[2];
                var width = column.ActualWidth > 0 ? column.ActualWidth : column.Width.Value;
                _savedPanel = (content, side.IsVisible ? width : null);
                workspace.SizeChanged -= OnWorkspaceResized;
                side.Child = null;
            }
            sidebar.Detach();
            left.PropertyChanged -= ItemsChanged;
            right.PropertyChanged -= ItemsChanged;
            button.Flyout = null;
            deck.Clear();
            if (_attached != null) _attached.PropertyChanged -= StateChanged;
            _attached = null;
        };
#endif
    }

    internal Control UserChipAnchor => SidebarPanel.UserChipAnchor;
    internal Popup UserMenu => SidebarPanel.UserMenu;
    internal void RemoveCachedPage(object page) => NativePageHost.RemovePage(page);
    internal void ClearCachedPages() => NativePageHost.Clear();
    internal int ReleaseHiddenPages(object? protectedPage) => NativePageHost.ReleaseHiddenPages(protectedPage);
    internal void ConfigureNativePageCache(int capacity, TimeSpan timeout)
    {
#if DEBUG
        _cachePolicy = (capacity, timeout);
#endif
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
        ApplyTheme(state);
        SidebarPanel.AttachState();
        UpdateChrome();
    }

    private void ApplyTheme(ShellState state)
    {
        _themeMenu.SystemLabel = state.Text.ThemeSystem;
        _themeMenu.LightLabel = state.Text.ThemeLight;
        _themeMenu.DarkLabel = state.Text.ThemeDark;
        _themeMenu.Mode = state.ThemeMode;
        Avalonia.Automation.AutomationProperties.SetName(ThemeButton, state.Text.ThemeMenuName);
    }

#if DEBUG
    private void RefreshChrome()
    {
        if (_attached is not { } state) return;
        // Reevaluate the current state without rewiring handlers or reparenting host slots.
        state.RefreshBindings();
        ApplyTheme(state);
        UpdateChrome();
        if (IsPanelOpen) LimitPanelWidth(WorkspaceColumns.Bounds.Width);
    }
#endif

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
