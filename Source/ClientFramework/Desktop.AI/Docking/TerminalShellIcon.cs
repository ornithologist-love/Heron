using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Files;

namespace Heron.ClientFramework.AI;

internal static class TerminalShellIcon
{
    public static Control For(string? profileID) => profileID switch
    {
        "git-bash" => WorkspaceFileIcon.For(".git"),
        "pwsh" or "windows-powershell" or "cmd" or "bash" or "zsh" => new ShellBadge(profileID),
        _ => new FluentIcon { Icon = Icon.WindowConsole, IconSize = IconSize.Size16, VerticalAlignment = VerticalAlignment.Center },
    };

    private sealed class ShellBadge : Control
    {
        private static readonly Typeface MonoBold = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
        private readonly string _id;

        public ShellBadge(string id)
        {
            _id = id;
            Width = Height = 16;
            VerticalAlignment = VerticalAlignment.Center;
            IsHitTestVisible = false;
            ActualThemeVariantChanged += static (sender, _) => ((ShellBadge)sender!).InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var light = ActualThemeVariant == ThemeVariant.Light;
            var rect = new Rect(0.5, 1.5, 15, 13);
            switch (_id)
            {
                case "pwsh":
                    DrawRounded(context, rect, 3, "#1B2330", light ? "#334155" : "#4E6580");
                    DrawPromptChevron(context, "#F8FAFC", "#38BDF8", offsetY: 0);
                    break;

                case "windows-powershell":
                    DrawRounded(context, rect, 3, light ? "#1D4ED8" : "#2563EB", light ? "#1E40AF" : "#60A5FA");
                    DrawPromptChevron(context, "#FFFFFF", "#DBEAFE", offsetY: 0);
                    break;

                case "cmd":
                    DrawRounded(context, rect, 2.5, "#18181B", light ? "#52525B" : "#52525B");
                    context.FillRectangle(new SolidColorBrush(Color.Parse(light ? "#D4D4D8" : "#A1A1AA")), new Rect(1.5, 2.5, 13, 2.5));
                    DrawPromptChevron(context, "#F4F4F5", "#A1A1AA", offsetY: 1.5);
                    break;

                case "bash":
                    DrawRounded(context, rect, 3, "#1D2B27", light ? "#2E4740" : "#3E6B5E");
                    DrawGlyph(context, "$_", "#4ADE80", 7.8, 3.1, 3.0);
                    break;

                case "zsh":
                    DrawRounded(context, rect, 3, "#2A1F3D", light ? "#4C3575" : "#6D4AA6");
                    DrawGlyph(context, "%_", "#E9D5FF", 7.6, 2.6, 3.1);
                    break;
            }
        }

        private static void DrawRounded(DrawingContext context, Rect rect, double radius, string fillHex, string borderHex)
        {
            var fill = new SolidColorBrush(Color.Parse(fillHex));
            var pen = new Pen(new SolidColorBrush(Color.Parse(borderHex)), 1);
            context.DrawRectangle(fill, pen, rect, radius, radius);
        }

        private static void DrawPromptChevron(DrawingContext context, string chevronHex, string barHex, double offsetY)
        {
            var pen = new Pen(new SolidColorBrush(Color.Parse(chevronHex)), 1.55, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            var y = 5.4 + offsetY;
            context.DrawLine(pen, new Point(4.0, y), new Point(7.3, y + 2.4));
            context.DrawLine(pen, new Point(7.3, y + 2.4), new Point(4.0, y + 4.8));
            var barPen = new Pen(new SolidColorBrush(Color.Parse(barHex)), 1.45, lineCap: PenLineCap.Round);
            context.DrawLine(barPen, new Point(8.8, y + 4.6), new Point(12.2, y + 4.6));
        }

        private static void DrawGlyph(DrawingContext context, string text, string hex, double size, double x, double y)
        {
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoBold, size, new SolidColorBrush(Color.Parse(hex)));
            context.DrawText(formatted, new Point(x, y));
        }
    }
}
