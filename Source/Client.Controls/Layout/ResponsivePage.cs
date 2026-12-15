using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;

namespace Heron.ClientControls.Layout;

/// <summary>
///     Container-anchored responsive host. Tracks its own logical width (DIP) and toggles
///     <c>:compact</c>, <c>:standard</c>, and <c>:wide</c> pseudo-classes so pages adapt
///     consistently across 1080p, 2K, 4K, and split-screen windows without scaling fonts.
/// </summary>
[PseudoClasses(":compact", ":standard", ":wide")]
public class ResponsivePage : ContentControl
{
    public static readonly StyledProperty<double> CompactBreakpointProperty =
        AvaloniaProperty.Register<ResponsivePage, double>(nameof(CompactBreakpoint), 820d);

    public static readonly StyledProperty<double> WideBreakpointProperty =
        AvaloniaProperty.Register<ResponsivePage, double>(nameof(WideBreakpoint), 1360d);

    public static readonly DirectProperty<ResponsivePage, LayoutSizeMode> SizeModeProperty =
        AvaloniaProperty.RegisterDirect<ResponsivePage, LayoutSizeMode>(
            nameof(SizeMode), o => o.SizeMode);

    private LayoutSizeMode _sizeMode = LayoutSizeMode.Standard;

    public double CompactBreakpoint
    {
        get => GetValue(CompactBreakpointProperty);
        set => SetValue(CompactBreakpointProperty, value);
    }

    public double WideBreakpoint
    {
        get => GetValue(WideBreakpointProperty);
        set => SetValue(WideBreakpointProperty, value);
    }

    public LayoutSizeMode SizeMode
    {
        get => _sizeMode;
        private set => SetAndRaise(SizeModeProperty, ref _sizeMode, value);
    }

    static ResponsivePage()
    {
        HorizontalContentAlignmentProperty.OverrideDefaultValue<ResponsivePage>(Avalonia.Layout.HorizontalAlignment.Stretch);
        VerticalContentAlignmentProperty.OverrideDefaultValue<ResponsivePage>(Avalonia.Layout.VerticalAlignment.Stretch);
    }

    public ResponsivePage()
    {
        UpdatePseudoClasses(_sizeMode);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty ||
            change.Property == CompactBreakpointProperty ||
            change.Property == WideBreakpointProperty)
        {
            UpdateSizeMode(Bounds.Width);
        }
    }

    private void UpdateSizeMode(double width)
    {
        if (width <= 0 || double.IsNaN(width)) return;
        var next = width < CompactBreakpoint
            ? LayoutSizeMode.Compact
            : width >= WideBreakpoint
                ? LayoutSizeMode.Wide
                : LayoutSizeMode.Standard;
        if (next == _sizeMode) return;
        SizeMode = next;
        UpdatePseudoClasses(next);
    }

    private void UpdatePseudoClasses(LayoutSizeMode mode)
    {
        PseudoClasses.Set(":compact", mode == LayoutSizeMode.Compact);
        PseudoClasses.Set(":standard", mode == LayoutSizeMode.Standard);
        PseudoClasses.Set(":wide", mode == LayoutSizeMode.Wide);
    }
}
