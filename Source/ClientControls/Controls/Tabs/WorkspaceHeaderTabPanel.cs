using Avalonia;
using Avalonia.Controls;

namespace Heron.ClientControls.Tabs;

// The scroll viewer measures its content with unbounded width. The strip passes
// in the viewport explicitly, so only the tabs compete for that width, not the tools.
internal sealed class WorkspaceHeaderTabPanel : StackPanel
{
    private const double Preferred = 160, Minimum = 32, ActivePreferred = 88, ActiveMinimum = 64;
    private double _viewport = double.PositiveInfinity;
    private double[] _widths = [];
    private double[] _lefts = [];
    public WorkspaceHeaderTab? Active { get; set; }
    public bool IsCompressed { get; private set; }

    public void SetViewport(double width)
    {
        if (_viewport == width) return;
        _viewport = width;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!double.IsFinite(_viewport))
        {
            _widths = [];
            IsCompressed = false;
            return base.MeasureOverride(availableSize);
        }
        var count = Children.Count;
        IsCompressed = false;
        if (count == 0) { _widths = []; return default; }

        var budget = Math.Max(0, _viewport - Spacing * (count - 1));
        var hasActive = Active != null && Children.Contains(Active);
        var shared = Math.Min(Preferred, budget / count);
        var otherCount = count - (hasActive ? 1 : 0);
        // Give the current tab 88 DIP when possible, but let it shrink to 64
        // before scrolling the others out of view. Below 64 only a pane that
        // cannot fit even the current tab gets an icon-only current tab.
        var activeTarget = Math.Clamp(budget - otherCount * Minimum, ActiveMinimum, ActivePreferred);
        var active = hasActive ? Math.Max(Minimum, Math.Max(shared, Math.Min(activeTarget, budget))) : 0;
        var other = otherCount == 0 ? active : Math.Clamp((budget - active) / otherCount, Minimum, Preferred);
        IsCompressed = count > 1 && other < Preferred;

        // Round edges, not each width, so fractional pixels never accumulate
        // into a clipped last tab at 125% or 150% scaling.
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var height = 0d;
        var right = 0d;
        _widths = new double[count];
        _lefts = new double[count];
        for (var i = 0; i < count; i++)
        {
            var tab = (WorkspaceHeaderTab)Children[i];
            var width = ReferenceEquals(tab, Active) ? active : other;
            var next = right + width + (i + 1 < count ? Spacing : 0);
            _lefts[i] = Math.Round(right * scale) / scale;
            _widths[i] = Math.Round((right + width) * scale) / scale - _lefts[i];
            tab.SetDensity(width, ReferenceEquals(tab, Active));
            tab.Measure(new Size(_widths[i], availableSize.Height));
            height = Math.Max(height, tab.DesiredSize.Height);
            right = next;
        }
        return new Size(Math.Round(right * scale) / scale, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_widths.Length != Children.Count || !double.IsFinite(_viewport)) return base.ArrangeOverride(finalSize);
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(_lefts[i], 0, _widths[i], finalSize.Height));
        return finalSize;
    }
}
