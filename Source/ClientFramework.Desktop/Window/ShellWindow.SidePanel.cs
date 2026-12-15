using Avalonia;
using Avalonia.Controls;

namespace Heron.ClientFramework.Shell;

public partial class ShellWindow
{
    private double _panelWidth = 660;
    private (int Original, int Shifted)? _panelShift;
    private double _normalPanelSpace;

    internal double PanelWidth
    {
        get => _layout.IsPanelOpen ? _layout.PanelWidth : _panelWidth;
        set => _panelWidth = value;
    }

    internal double WorkspaceWidth => Math.Max(MinWidth, ClientSize.Width - _normalPanelSpace);

    internal void TrackPanelSpace(double width)
    {
        if (WindowState == WindowState.Normal && _layout.IsPanelOpen && _normalPanelSpace > 0)
            _normalPanelSpace = width + _layout.DividerWidth;
    }

    internal void OpenSidePanel(Func<Control> create)
    {
        if (_layout.IsPanelOpen) return;
        _layout.MountPanel(create);
        _layout.ShowPanel(_panelWidth);
        PropertyChanged -= OnPanelWindowStateChanged;
        PropertyChanged += OnPanelWindowStateChanged;
        ExpandForPanel();
    }

    private void ExpandForPanel()
    {
        if (_normalPanelSpace > 0 || WindowState != WindowState.Normal || ClientSize.Width <= 0) return;
        var body = ClientSize.Width;
        var width = body + _panelWidth + _layout.DividerWidth;
        if (Screens.ScreenFromWindow(this) is { } screen)
        {
            var area = screen.WorkingArea;
            var frame = Math.Max(0, (FrameSize ?? ClientSize).Width - ClientSize.Width);
            var rightmost = area.Right - (int)Math.Ceiling((width + frame) * RenderScaling);
            var x = Math.Max(area.X, Math.Min(Position.X, rightmost));
            if (x != Position.X)
            {
                _panelShift = (Position.X, x);
                Position = new PixelPoint(x, Position.Y);
            }
        }
        _normalPanelSpace = width - body;
        Width = width;
    }

    internal void CloseSidePanel()
    {
        if (!_layout.IsPanelOpen) return;
        _panelWidth = _layout.PanelWidth;
        _layout.HidePanel();
        if (WindowState == WindowState.Normal || _normalPanelSpace == 0) RestoreWorkspace();
    }

    private void OnPanelWindowStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != WindowStateProperty || WindowState != WindowState.Normal) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (WindowState != WindowState.Normal) return;
            if (_layout.IsPanelOpen) ExpandForPanel();
            else RestoreWorkspace();
        });
    }

    private void RestoreWorkspace()
    {
        PropertyChanged -= OnPanelWindowStateChanged;
        if (_normalPanelSpace > 0) Width = WorkspaceWidth;
        _normalPanelSpace = 0;
        if (_panelShift is { } shift && Position.X == shift.Shifted)
            Position = new PixelPoint(shift.Original, Position.Y);
        _panelShift = null;
    }

    internal void ReleaseSidePanel()
    {
        CloseSidePanel();
        _layout.UnmountPanel();
    }

}

public sealed partial class ShellLayout
{
    internal bool IsPanelOpen => SideHost.IsVisible;
    internal double DividerWidth => Math.Round(SideDivider.Width * _window.RenderScaling) / _window.RenderScaling;
    internal double PanelWidth => PanelColumn.ActualWidth > 0 ? PanelColumn.ActualWidth : PanelColumn.Width.Value;
    private ColumnDefinition PanelColumn => WorkspaceColumns.ColumnDefinitions[2];

    internal void MountPanel(Func<Control> create) => SideHost.Child ??= create();
    internal void UnmountPanel() => SideHost.Child = null;

    internal void ShowPanel(double width)
    {
        PanelColumn.Width = new GridLength(width);
        SideHost.SizeChanged += OnPanelResized;
        WorkspaceColumns.SizeChanged += OnWorkspaceResized;
        LimitPanelWidth(WorkspaceColumns.Bounds.Width);
        SideHost.IsVisible = SideDivider.IsVisible = true;
    }

    private void OnPanelResized(object? sender, SizeChangedEventArgs args) =>
        _window.TrackPanelSpace(args.NewSize.Width);

    private void OnWorkspaceResized(object? sender, SizeChangedEventArgs args) =>
        LimitPanelWidth(args.NewSize.Width);

    private void LimitPanelWidth(double width)
    {
        // Keep the workbench usable even when the screen is narrower than both views.
        var available = Math.Max(0, width - DividerWidth);
        var workbench = _window.MinWidth;
        var max = Math.Clamp(available - workbench, Math.Min(380, available * 0.45), available);
        PanelColumn.MinWidth = Math.Min(380, max);
        PanelColumn.MaxWidth = max;
    }

    internal void HidePanel()
    {
        SideHost.SizeChanged -= OnPanelResized;
        WorkspaceColumns.SizeChanged -= OnWorkspaceResized;
        SideHost.IsVisible = SideDivider.IsVisible = false;
        PanelColumn.MinWidth = 0;
        PanelColumn.Width = new GridLength(0);
    }
}
