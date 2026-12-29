using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Heron.ClientControls.Chrome;

/// <summary>
///     Self-drawn card for <see cref="Avalonia.Controls.Primitives.Popup"/> content: rounded surface, divider border
///     and drop shadow, with an outer margin that leaves room for the shadow. Use a Popup instead of a Flyout so no
///     presenter background shows around the rounded corners (HeronTheme keeps <c>PopupRoot</c> transparent).
///     Compensate the margin in the popup offsets when aligning the card to its anchor.
/// </summary>
public class PopupCard : Border
{
    // A low-latency Windows swap chain can ignore alpha outside the card.
    // Apply the same rounded outline to the popup's pixels and hit-test area.
    public bool ClipNativePopup { get; init; }
    private (nint Handle, PixelRect Bounds, int Diameter)? _applied;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!ClipNativePopup || !OperatingSystem.IsWindows()) return;
        LayoutUpdated += ClipPopup;
        // Win32 may clear its initial region while positioning a newly shown popup.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _applied = null;
            ClipPopup(this, EventArgs.Empty);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated -= ClipPopup;
        _applied = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void ClipPopup(object? sender, EventArgs args)
    {
        if (TopLevel.GetTopLevel(this) is not PopupRoot root ||
            root.TryGetPlatformHandle() is not { Handle: not 0 } hwnd ||
            this.TranslatePoint(default, root) is not { } origin) return;
        var rect = PixelRect.FromRect(new Rect(origin, Bounds.Size), root.RenderScaling);
        var diameter = (int)Math.Round(2 * CornerRadius.TopLeft * root.RenderScaling);
        var shape = (hwnd.Handle, rect, diameter);
        if (rect.Width <= 0 || rect.Height <= 0 || _applied == shape) return;
        var region = CreateRoundRectRgn(rect.X, rect.Y, rect.Right + 1, rect.Bottom + 1, diameter, diameter);
        if (region == 0) return;
        _applied = shape;
        // Windows owns the region after a successful call, which may re-enter layout.
        if (SetWindowRgn(hwnd.Handle, region, true) == 0)
        {
            DeleteObject(region);
            _applied = null;
        }
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint region);
}
