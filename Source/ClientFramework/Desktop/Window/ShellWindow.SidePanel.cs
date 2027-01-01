using Avalonia;
using Avalonia.Controls;

namespace Heron.ClientFramework.Shell;

public partial class ShellWindow
{
    private double _panelWidth = 660;

    internal double PanelWidth
    {
        get => _layout.IsPanelOpen ? _layout.PanelWidth : _panelWidth;
        set => _panelWidth = value;
    }

    public bool IsSidePanelOpen(Control content) =>
        _layout.IsPanelOpen && ReferenceEquals(_layout.Panel, content);

    /// <summary>Share the current client area with a panel. Window placement belongs to Avalonia.</summary>
    public void ShowSidePanel(Control content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (_layout.Panel != null && !ReferenceEquals(_layout.Panel, content))
            throw new InvalidOperationException("The side panel is already occupied.");
        _layout.Panel = content;
        if (!_layout.IsPanelOpen) _layout.ShowPanel(_panelWidth);
    }

    /// <summary>Keep a hidden view mounted until its owner releases it.</summary>
    public void HideSidePanel(Control content, bool release = false)
    {
        if (!ReferenceEquals(_layout.Panel, content)) return;
        if (_layout.IsPanelOpen)
        {
            _panelWidth = _layout.PanelWidth;
            _layout.HidePanel();
        }
        if (release) _layout.Panel = null;
    }
}

public sealed partial class ShellLayout
{
    internal bool IsPanelOpen => SideHost.IsVisible;
    private double DividerWidth => Math.Round(SideDivider.Width * _window.RenderScaling) / _window.RenderScaling;
    internal double PanelWidth => PanelColumn.ActualWidth > 0 ? PanelColumn.ActualWidth : PanelColumn.Width.Value;
    private ColumnDefinition PanelColumn => WorkspaceColumns.ColumnDefinitions[2];

    internal Control? Panel { get => SideHost.Child; set => SideHost.Child = value; }

    internal void ShowPanel(double width)
    {
        PanelColumn.Width = new GridLength(width);
        WorkspaceColumns.SizeChanged += OnWorkspaceResized;
        LimitPanelWidth(WorkspaceColumns.Bounds.Width);
        SideHost.IsVisible = SideDivider.IsVisible = true;
    }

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
        WorkspaceColumns.SizeChanged -= OnWorkspaceResized;
        SideHost.IsVisible = SideDivider.IsVisible = false;
        PanelColumn.MinWidth = 0;
        PanelColumn.Width = new GridLength(0);
    }
}
