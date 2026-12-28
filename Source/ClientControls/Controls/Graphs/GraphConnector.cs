using Avalonia;
using Avalonia.Media;

namespace Heron.ClientControls.Graphs;

/// <summary>Curves in graph coordinates. A return lane routes a backward edge around the nodes.</summary>
public static class GraphConnector
{
    public static StreamGeometry Curve(Point from, Point to, double? returnLane = null,
        bool exitBottom = false, bool enterBottom = false)
    {
        var path = new StreamGeometry();
        using var context = path.Open();
        context.BeginFigure(from, false);
        if (returnLane is { } bypass && to.X > from.X + 8)
        {
            double bend = Math.Min(34, (to.X - from.X) / 4);
            context.CubicBezierTo(from + (exitBottom ? new Vector(0, 16) : new Vector(bend, 0)),
                new(from.X, bypass), new(from.X + bend, bypass));
            context.LineTo(new(to.X - bend, bypass));
            context.CubicBezierTo(new(to.X, bypass), to + (enterBottom ? new Vector(0, 16) : new Vector(-bend, 0)), to);
        }
        else if (returnLane is { } lane)
        {
            context.CubicBezierTo(from + new Vector(54, 0), new(from.X + 54, lane), new(from.X, lane));
            context.LineTo(new(to.X, lane));
            context.CubicBezierTo(new(to.X - 54, lane), to - new Vector(54, 0), to);
        }
        else
        {
            double bend = Math.Clamp((to.X - from.X) * .52, 12, 320);
            context.CubicBezierTo(from + new Vector(bend, 0), to - new Vector(bend, 0), to);
        }
        context.EndFigure(false);
        return path;
    }

    public static void Arrow(DrawingContext context, Pen pen, Point end, bool upwards = false)
    {
        var back = upwards ? new Vector(0, 1) : new Vector(-1, 0);
        var side = new Vector(back.Y, -back.X);
        context.DrawLine(pen, end + back * 5, end + back * 15 + side * 6);
        context.DrawLine(pen, end + back * 5, end + back * 15 - side * 6);
    }
}
