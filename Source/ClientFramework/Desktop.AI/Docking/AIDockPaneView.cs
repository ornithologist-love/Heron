using Heron.ClientControls.Tabs;
using Heron.ClientFramework.Infrastructure;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using FluentIcons.Common;

namespace Heron.ClientFramework.AI;

internal sealed record AIDockPaneTab(string Id, string Title, Control View, Action<bool> SetSurfaceVisible, Icon Icon,
    string? FilePath = null, string? Provider = null)
{
    public Control? CreateIdentity() => View is AILocalTerminal terminal
        ? terminal.Profile?.CreateIcon() : DockChrome.ProviderIcon(Provider);
}

internal sealed class AIDockPaneView : Grid
{
    private readonly Dictionary<string, WorkspaceHeaderTab> _headers = new(StringComparer.Ordinal);
    private readonly Panel _body = new();
    private readonly WorkspaceHeaderTabStrip _strip;
    private readonly Button _add;
    private bool _closeKeyDown;
    private bool _syncingTabs;
    private AIDockPaneTab? _activeTab;
    private readonly DockDropOverlay _drop = new();
    private readonly Border _headerBar;
    private readonly Grid _bar;
    private readonly Popup _dropPopup = new()
    {
        ShouldUseOverlayLayer = false,
        IsHitTestVisible = false,
        Placement = PlacementMode.AnchorAndGravity,
        PlacementAnchor = PopupAnchor.TopLeft,
        PlacementGravity = PopupGravity.BottomRight,
        PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.None,
        WindowManagerAddShadowHint = false,
    };
    private readonly Popup _chooser = new()
    {
        // A native popup stays above WebViews in this pane and in adjacent panes.
        ShouldUseOverlayLayer = false,
        IsLightDismissEnabled = true,
        Placement = PlacementMode.Bottom,
        VerticalOffset = 6,
        WindowManagerAddShadowHint = false,
    };

    public AIDockPaneView(string paneId)
    {
        PaneId = paneId;
        RowDefinitions = new RowDefinitions("Auto,*");
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));

        _strip = new WorkspaceHeaderTabStrip { AllowReorder = true, AllowDocking = true, RevealSelection = true, CompressTabs = true };
        AutomationProperties.SetName(_strip, "标签页");

        _add = WorkspaceHeaderTab.Tool(Icon.Add, "新建标签");
        _add.Click += (_, _) => AddRequested?.Invoke(this, _add);

        _bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), HorizontalAlignment = HorizontalAlignment.Left };
        _bar.Children.Add(_strip);
        Grid.SetColumn(_add, 1);
        _bar.Children.Add(_add);
        _headerBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = _bar,
        };
        _headerBar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        _headerBar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (_chooser.IsOpen && e.Key == Key.Escape)
            {
                CloseChooser();
                _add.Focus();
                e.Handled = true;
                return;
            }
            var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key != Key.W || e.KeyModifiers != modifier || _strip.SelectedTab?.Tag is not string id) return;
            // A plugin workspace owns the shortcuts for its inner documents.
            if (e.Source is Visual source && source.FindAncestorOfType<PluginDockTab>() is { IsDocument: false }) return;
            e.Handled = true;
            if (_closeKeyDown) return;
            _closeKeyDown = true;
            TabClosed?.Invoke(id);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.W) _closeKeyDown = false; }, RoutingStrategies.Tunnel, true);
        LostFocus += (_, _) => { if (!IsKeyboardFocusWithin) _closeKeyDown = false; };

        _body.HorizontalAlignment = HorizontalAlignment.Stretch;
        _body.VerticalAlignment = VerticalAlignment.Stretch;
        _body.Bind(Panel.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));

        Children.Add(_headerBar);
        Grid.SetRow(_body, 1);
        Children.Add(_body);
        _dropPopup.PlacementTarget = this;
        _dropPopup.Child = _drop;
        Children.Add(_dropPopup);
        Children.Add(_chooser);
        _chooser.Closed += (_, _) => _chooser.Child = null;
        AttachedToVisualTree += (_, _) => UpdateActiveSurface();
        DetachedFromVisualTree += (_, _) =>
        {
            _activeTab?.SetSurfaceVisible(false);
            CloseChooser();
            HideDrop();
        };
        SizeChanged += (_, _) =>
        {
            if (!_dropPopup.IsOpen) return;
            _drop.Width = Bounds.Width;
            _drop.Height = Bounds.Height;
        };

        _strip.SelectionChanged += tab =>
        {
            if (!_syncingTabs && tab?.Tag is string id) TabActivated?.Invoke(id);
        };
        _strip.TabDragMoved += (tab, point) =>
        {
            if (tab.Tag is string id) TabDragMoved?.Invoke(id, _strip, point);
        };
        _strip.TabDragCompleted += (tab, point) =>
        {
            if (tab.Tag is string id) TabDragCompleted?.Invoke(id, _strip, point);
        };
        _strip.TabDragCancelled += () => TabDragCancelled?.Invoke();
        _strip.OrderChanged += () =>
        {
            TabOrderChanged?.Invoke(_strip.Tabs.Select(tab => tab.Tag as string).Where(id => id != null).Cast<string>().ToArray());
        };
    }

    public string PaneId { get; }
    public WorkspaceHeaderTabStrip Strip => _strip;
    public Button AddButton => _add;
    public bool IsHeaderPoint(PixelPoint screen) => new Rect(0, 0, Bounds.Width, _headerBar.Bounds.Height).Contains(this.PointToClient(screen));
    public Panel TabBody => _body;
    public void FocusSelectedHeader() => _strip.SelectedTab?.SelectButton.Focus();
    public void ShowDrop(DockDropZone zone)
    {
        _drop.Width = Bounds.Width;
        _drop.Height = Bounds.Height;
        _drop.ShowZone(zone);
        _dropPopup.IsOpen = true;
    }
    public void HideDrop() { _dropPopup.IsOpen = false; _drop.Hide(); }
    public void ShowChooser(Control anchor, Control content)
    {
        if (_chooser.IsOpen) { CloseChooser(); return; }
        _chooser.PlacementTarget = anchor;
        _chooser.Child = content;
        _chooser.IsOpen = true;
        content.GetVisualDescendants().OfType<Button>().FirstOrDefault()?.Focus();
    }

    public void CloseChooser() => _chooser.IsOpen = false;

    public event Action<AIDockPaneView, Control>? AddRequested;
    public event Action<string>? TabActivated;
    public event Action<string>? TabClosed;
    public event Action<string, WorkspaceHeaderTabStrip, Point>? TabDragMoved;
    public event Action<string, WorkspaceHeaderTabStrip, Point>? TabDragCompleted;
    public event Action? TabDragCancelled;
    public event Action<IReadOnlyList<string>>? TabOrderChanged;

    public void SyncTabs(IReadOnlyList<AIDockPaneTab> tabs, string? activeId, Control? retained = null)
    {
        _syncingTabs = true;
        try
        {
            foreach (var header in _headers.Values.ToArray())
            {
                if (tabs.Any(tab => tab.Id == header.Tag as string)) continue;
                if (header.CloseButton is { } close) close.Click -= OnCloseClicked;
                _strip.Remove(header);
                _headers.Remove(header.Tag as string ?? "");
            }

            foreach (var tab in tabs)
            {
                if (!_headers.TryGetValue(tab.Id, out var header))
                {
                    header = new WorkspaceHeaderTab(tab.Title, tab.Icon, tab.FilePath ?? tab.Title,
                        OperatingSystem.IsMacOS() ? "关闭标签 (⌘W)" : "关闭标签 (Ctrl+W)",
                        identity: tab.CreateIdentity(), adaptive: true) { Tag = tab.Id };
                    if (header.CloseButton is { } close) close.Click += OnCloseClicked;
                    _headers[tab.Id] = header;
                    _strip.Add(header);
                }
                else header.Title = tab.Title;
            }

            _strip.SyncOrder(tabs.Select(tab => _headers[tab.Id]).ToArray());

            // Ordering headers does not move any WebView in or out of the visual tree.
            RemoveObsoleteViews(tabs, retained);
            if (retained != null && !ReferenceEquals(retained.Parent, _body))
            {
                retained.Detach();
                _body.Children.Add(retained);
            }

            foreach (var tab in tabs)
            {
                if (!_body.Children.Contains(tab.View))
                {
                    tab.View.Detach();
                    _body.Children.Add(tab.View);
                }
                tab.View.HorizontalAlignment = HorizontalAlignment.Stretch;
                tab.View.VerticalAlignment = VerticalAlignment.Stretch;
            }

            if (activeId != null && _headers.TryGetValue(activeId, out var selected))
                _strip.SelectedTab = selected;
            else if (tabs.Count == 0)
                _strip.SelectedTab = null;
        }
        finally { _syncingTabs = false; }
    }

    public void UpdateTabHeader(AIDockPaneTab tab)
    {
        if (!_headers.TryGetValue(tab.Id, out var header)) return;
        header.Title = tab.Title;
        ToolTip.SetTip(header.SelectButton, tab.FilePath ?? tab.Title);
        header.SetIcon(tab.Icon, tab.CreateIdentity());
    }

    public void RemoveObsoleteViews(IReadOnlyList<AIDockPaneTab> tabs, Control? retained = null)
    {
        var desiredViews = tabs.Select(tab => tab.View).ToHashSet();
        if (retained != null) desiredViews.Add(retained);
        foreach (var view in _body.Children.Where(view => !desiredViews.Contains(view)).ToArray())
            _body.Children.Remove(view);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NativeWebViewPageVisibility.IsActiveProperty) UpdateActiveSurface();
    }

    private void UpdateActiveSurface()
    {
        // A kept-alive plugin can be transparent while its native child HWND is still visible.
        if (_activeTab is { } tab && ReferenceEquals(tab.View.Parent, _body))
            tab.SetSurfaceVisible(VisualRoot != null && NativeWebViewPageVisibility.GetIsActive(this));
    }

    public void SetSurfacesVisible(IReadOnlyList<AIDockPaneTab> tabs, string? activeId)
    {
        foreach (var tab in tabs)
        {
            var active = tab.Id == activeId;
            tab.View.IsVisible = active;
            if (!active) tab.SetSurfaceVisible(false);
        }
        _activeTab = tabs.FirstOrDefault(tab => tab.Id == activeId);
        UpdateActiveSurface();
    }

    private void OnCloseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            e.Handled = true;
            var header = _headers.Values.FirstOrDefault(tab => ReferenceEquals(tab.CloseButton, button));
            if (header?.Tag is string id) TabClosed?.Invoke(id);
        }
    }
}
