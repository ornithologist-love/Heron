using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace Heron.ClientControls.Overlays;

/// <summary>
/// A non-modal side panel embedded as the last child of a page's root panel. It slides in from the
/// right edge, leaves the rest of the page interactive, and can be resized from its left edge.
/// The caller owns the content and the business actions; this control owns the chrome, the width
/// policy, the slide animation and the resize handle.
/// </summary>
/// <remarks>
/// <see cref="Closing"/> fires as soon as a close begins, so in-flight work can be cancelled while
/// the panel is still animating out. <see cref="Closed"/> fires once the panel is hidden, which is
/// where content may be released. Closing again while the slide-out is still running finishes it
/// immediately.
/// </remarks>
public class SidePeek : ContentControl
{
    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<SidePeek, bool>(nameof(IsOpen), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SidePeek, string?>(nameof(Title));
    public static readonly StyledProperty<string?> DetailProperty =
        AvaloniaProperty.Register<SidePeek, string?>(nameof(Detail));
    public static readonly StyledProperty<object?> HeaderActionsProperty =
        AvaloniaProperty.Register<SidePeek, object?>(nameof(HeaderActions));
    public static readonly StyledProperty<string?> StatusMessageProperty =
        AvaloniaProperty.Register<SidePeek, string?>(nameof(StatusMessage));
    public static readonly StyledProperty<bool> IsBusyProperty =
        AvaloniaProperty.Register<SidePeek, bool>(nameof(IsBusy));
    public static readonly StyledProperty<double> PaneWidthProperty =
        AvaloniaProperty.Register<SidePeek, double>(nameof(PaneWidth), double.NaN, defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<double> MinPaneWidthProperty =
        AvaloniaProperty.Register<SidePeek, double>(nameof(MinPaneWidth), 420);
    public static readonly StyledProperty<double> ReservedHostWidthProperty =
        AvaloniaProperty.Register<SidePeek, double>(nameof(ReservedHostWidth), 80);
    public static readonly StyledProperty<bool> IsResizableProperty =
        AvaloniaProperty.Register<SidePeek, bool>(nameof(IsResizable), true);

    private const double KeyboardResizeStep = 24;
    private const int CloseAnimationMilliseconds = 245;

    private Border? _panel;
    private Border? _resizeHandle;
    private Button? _closeButton;
    private Control? _headerActions;
    private Control? _statusPanel;
    private IPointer? _resizePointer;
    private double _resizeAnchor;
    private double _resizeStartWidth;
    private int _version;
    private bool _shown;
    private bool _closeAnimates = true;

    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }
    public object? HeaderActions { get => GetValue(HeaderActionsProperty); set => SetValue(HeaderActionsProperty, value); }
    public string? StatusMessage { get => GetValue(StatusMessageProperty); set => SetValue(StatusMessageProperty, value); }
    public bool IsBusy { get => GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

    /// <summary>The width the caller asked for; <see cref="double.NaN"/> means half the host width.</summary>
    public double PaneWidth { get => GetValue(PaneWidthProperty); set => SetValue(PaneWidthProperty, value); }
    public double MinPaneWidth { get => GetValue(MinPaneWidthProperty); set => SetValue(MinPaneWidthProperty, value); }

    /// <summary>Host width kept free so the page behind the pane stays reachable.</summary>
    public double ReservedHostWidth { get => GetValue(ReservedHostWidthProperty); set => SetValue(ReservedHostWidthProperty, value); }
    public bool IsResizable { get => GetValue(IsResizableProperty); set => SetValue(IsResizableProperty, value); }

    public event EventHandler? Closing;
    public event EventHandler? Closed;

    public SidePeek()
    {
        IsVisible = false;
        AutomationNameFallback.Bind(this, TitleProperty);
    }

    public void Open() => SetCurrentValue(IsOpenProperty, true);

    public void Close(bool animate = true)
    {
        if (IsOpen)
        {
            _closeAnimates = animate;
            SetCurrentValue(IsOpenProperty, false);
            return;
        }

        // A slide-out is still running; the caller wants the pane gone now.
        if (!IsVisible) return;
        Closing?.Invoke(this, EventArgs.Empty);
        CompleteClose();
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        DetachTemplateParts();
        base.OnApplyTemplate(e);
        _panel = e.NameScope.Find<Border>("PART_Panel");
        _resizeHandle = e.NameScope.Find<Border>("PART_ResizeHandle");
        _closeButton = e.NameScope.Find<Button>("PART_Close");
        _headerActions = e.NameScope.Find<Control>("PART_HeaderActions");
        _statusPanel = e.NameScope.Find<Control>("PART_StatusPanel");
        if (_closeButton != null) _closeButton.Click += CloseClicked;
        if (_resizeHandle != null)
        {
            _resizeHandle.PointerPressed += OnResizePressed;
            _resizeHandle.PointerMoved += OnResizeMoved;
            _resizeHandle.PointerReleased += OnResizeReleased;
            _resizeHandle.PointerCaptureLost += OnResizeCaptureLost;
            _resizeHandle.KeyDown += OnResizeKeyDown;
        }

        UpdatePaneWidth();
        UpdateOptionalContent();
        if (_panel != null) _panel.IsHitTestVisible = _shown;
        // IsOpen may be set before the template exists; start the slide-in once the pane is available.
        if (!IsOpen || _shown) return;
        PlaceOffscreen();
        BeginOpen();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopResize();
        Close(animate: false);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty || change.Property == PaneWidthProperty ||
            change.Property == MinPaneWidthProperty || change.Property == ReservedHostWidthProperty)
            UpdatePaneWidth();
        if (change.Property == HeaderActionsProperty || change.Property == StatusMessageProperty ||
            change.Property == IsResizableProperty)
            UpdateOptionalContent();
        if (change.Property != IsOpenProperty) return;

        if (IsOpen)
        {
            BeginOpen();
            return;
        }

        var animate = _closeAnimates;
        _closeAnimates = true;
        BeginClose(animate);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsOpen || e.Handled || e.Key != Key.Escape) return;
        Close();
        e.Handled = true;
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void BeginOpen()
    {
        var version = ++_version;
        UpdatePaneWidth();
        if (!IsVisible) PlaceOffscreen();

        SetCurrentValue(IsVisibleProperty, true);
        if (_panel != null) _panel.IsHitTestVisible = true;
        if (_shown) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_version != version || !IsOpen || _panel == null) return;
            _shown = true;
            _panel.RenderTransform = Offset(0);
        }, DispatcherPriority.Background);
    }

    private void BeginClose(bool animate)
    {
        StopResize();
        var version = ++_version;
        var wasShown = _shown;
        _shown = false;
        if (_panel != null) _panel.IsHitTestVisible = false;
        Closing?.Invoke(this, EventArgs.Empty);
        if (!animate || !wasShown || _panel == null)
        {
            CompleteClose();
            return;
        }

        _panel.RenderTransform = Offset(_panel.Width + 1);
        _ = FinishCloseAsync(version);
    }

    private async Task FinishCloseAsync(int version)
    {
        await Task.Delay(CloseAnimationMilliseconds).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_version != version) return;
            CompleteClose();
        });
    }

    private void CompleteClose()
    {
        ++_version;
        _shown = false;
        SetCurrentValue(IsVisibleProperty, false);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts the pane outside its clipped container without animating, so the slide-in starts off screen.</summary>
    private void PlaceOffscreen()
    {
        if (_panel == null) return;
        var transitions = _panel.Transitions;
        _panel.Transitions = null;
        _panel.RenderTransform = Offset(_panel.Width + 1);
        _panel.Transitions = transitions;
    }

    private static TransformOperations Offset(double x) =>
        TransformOperations.Parse(FormattableString.Invariant($"translateX({Math.Round(double.IsFinite(x) ? x : 0)}px)"));

    private void UpdatePaneWidth()
    {
        if (_panel == null) return;
        var available = Math.Max(0, Bounds.Width - ReservedHostWidth);
        if (available <= 0) return;
        // Default to half the host so page and pane stay comparable; a dragged width wins until the host shrinks past it.
        var preferred = double.IsNaN(PaneWidth) ? Math.Max(MinPaneWidth, Bounds.Width * .5) : PaneWidth;
        _panel.Width = Math.Clamp(preferred, Math.Min(MinPaneWidth, available), available);
    }

    private void UpdateOptionalContent()
    {
        if (_headerActions != null) _headerActions.IsVisible = HeaderActions != null;
        if (_statusPanel != null) _statusPanel.IsVisible = !string.IsNullOrWhiteSpace(StatusMessage);
        if (_resizeHandle != null) _resizeHandle.IsVisible = IsResizable;
    }

    private void ResizeTo(double width)
    {
        SetCurrentValue(PaneWidthProperty, width);
        UpdatePaneWidth();
        if (_panel != null) SetCurrentValue(PaneWidthProperty, _panel.Width);
    }

    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_resizeHandle == null || _panel == null || _resizePointer != null || !_shown ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        _resizeHandle.Focus();
        _resizeAnchor = e.GetPosition(this).X;
        _resizeStartWidth = _panel.Width;
        _resizePointer = e.Pointer;
        e.Pointer.Capture(_resizeHandle);
        _resizeHandle.Classes.Set("dragging", true);
        e.Handled = true;
    }

    private void OnResizeMoved(object? sender, PointerEventArgs e)
    {
        if (_resizePointer != e.Pointer) return;
        ResizeTo(_resizeStartWidth + _resizeAnchor - e.GetPosition(this).X);
        e.Handled = true;
    }

    private void OnResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizePointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        StopResize();
        e.Handled = true;
    }

    private void OnResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_resizePointer != e.Pointer) return;
        _resizePointer = null;
        _resizeHandle?.Classes.Set("dragging", false);
    }

    private void OnResizeKeyDown(object? sender, KeyEventArgs e)
    {
        if (_panel == null || e.Key is not (Key.Left or Key.Right)) return;
        ResizeTo(_panel.Width + (e.Key == Key.Left ? KeyboardResizeStep : -KeyboardResizeStep));
        e.Handled = true;
    }

    private void StopResize()
    {
        var pointer = _resizePointer;
        _resizePointer = null;
        _resizeHandle?.Classes.Set("dragging", false);
        pointer?.Capture(null);
    }

    private void DetachTemplateParts()
    {
        if (_closeButton != null) _closeButton.Click -= CloseClicked;
        if (_resizeHandle != null)
        {
            _resizeHandle.PointerPressed -= OnResizePressed;
            _resizeHandle.PointerMoved -= OnResizeMoved;
            _resizeHandle.PointerReleased -= OnResizeReleased;
            _resizeHandle.PointerCaptureLost -= OnResizeCaptureLost;
            _resizeHandle.KeyDown -= OnResizeKeyDown;
        }

        _panel = null;
        _resizeHandle = null;
        _closeButton = null;
        _headerActions = null;
        _statusPanel = null;
    }
}
