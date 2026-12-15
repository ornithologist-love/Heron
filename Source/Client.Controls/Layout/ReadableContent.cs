using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Heron.ClientControls.Layout;

/// <summary>
///     Enforces a readability ceiling (default 1040 DIP) for detail/form/card streams so
///     wide and 4K windows never stretch labels and trailing actions across an empty canyon,
///     while still filling 100% of available width below the ceiling.
/// </summary>
public class ReadableContent : Decorator
{
    public const double DefaultMaxWidth = 1040d;

    public static readonly StyledProperty<double> ContentMaxWidthProperty =
        AvaloniaProperty.Register<ReadableContent, double>(nameof(ContentMaxWidth), DefaultMaxWidth);

    public static readonly StyledProperty<HorizontalAlignment> ContentAlignmentProperty =
        AvaloniaProperty.Register<ReadableContent, HorizontalAlignment>(
            nameof(ContentAlignment), HorizontalAlignment.Left);

    public double ContentMaxWidth
    {
        get => GetValue(ContentMaxWidthProperty);
        set => SetValue(ContentMaxWidthProperty, value);
    }

    public HorizontalAlignment ContentAlignment
    {
        get => GetValue(ContentAlignmentProperty);
        set => SetValue(ContentAlignmentProperty, value);
    }

    static ReadableContent()
    {
        HorizontalAlignmentProperty.OverrideDefaultValue<ReadableContent>(HorizontalAlignment.Stretch);
        AffectsMeasure<ReadableContent>(ContentMaxWidthProperty);
        AffectsArrange<ReadableContent>(ContentMaxWidthProperty, ContentAlignmentProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null) return default;
        var cap = double.IsInfinity(ContentMaxWidth) ? availableSize.Width : Math.Min(availableSize.Width, ContentMaxWidth);
        Child.Measure(new Size(cap, availableSize.Height));
        var width = double.IsInfinity(availableSize.Width) ? Child.DesiredSize.Width : availableSize.Width;
        return new Size(width, Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child == null) return finalSize;
        var width = double.IsInfinity(ContentMaxWidth) ? finalSize.Width : Math.Min(finalSize.Width, ContentMaxWidth);
        var x = ContentAlignment switch
        {
            HorizontalAlignment.Center => Math.Max(0, (finalSize.Width - width) / 2),
            HorizontalAlignment.Right => Math.Max(0, finalSize.Width - width),
            _ => 0,
        };
        Child.Arrange(new Rect(x, 0, width, finalSize.Height));
        return finalSize;
    }
}
