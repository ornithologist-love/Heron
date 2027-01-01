using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;

namespace Heron.ClientFramework.Shell;

// StateDot.tsx / StateDot.module.css: all running sessions share one phase.
public sealed class SidebarSpinner : TemplatedControl
{
    private static readonly KeySpline Ease = new(0.42, 0, 0.58, 1);
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private bool _framePending;
    private bool _animate;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        const uint GetClientAreaAnimation = 0x1042;
        _animate = !OperatingSystem.IsWindows() || !SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) || enabled != 0;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var phase = _animate ? Clock.Elapsed.TotalSeconds % 1.5 / 1.5 : 0;
        var pulse = _animate ? Ease.GetSplineProgress(1 - Math.Abs(2 * phase - 1)) : 0.5;
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) size = 14;
        var scale = size / 24d;
        var stroke = Math.Clamp(2 * scale, 1.2, 2.0);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = Math.Max(1, size / 2 - stroke);
        using (context.PushOpacity(0.25))
            context.DrawEllipse(null, new Pen(Foreground, stroke), center, radius, radius);
        // Avalonia measures dash lengths in stroke widths, SVG in viewBox units.
        var dash = new ImmutableDashStyle([6 + 6 * pulse, 75], -3 * pulse);
        using (context.PushTransform(Matrix.CreateRotation(phase * Math.Tau, center)))
            context.DrawEllipse(null, new Pen(Foreground, stroke, dash, PenLineCap.Round), center, radius, radius);

        if (!_animate || _framePending || TopLevel.GetTopLevel(this) is not { } root) return;
        _framePending = true;
        root.RequestAnimationFrame(_ =>
        {
            _framePending = false;
            if (IsEffectivelyVisible) InvalidateVisual();
        });
    }
}
