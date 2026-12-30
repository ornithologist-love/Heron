using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Heron.ClientControls.Chrome;

/// <summary>Limit an opaque borderless HWND to its visible card, including hit testing.</summary>
public sealed class NativeSurface : AvaloniaObject
{
    // Win32 can report Transparent even when the low-latency swap chain ignores alpha.
    public static bool UseOpaqueSwapChain { get; set; }

    public static readonly AttachedProperty<bool> ClipToCardProperty =
        AvaloniaProperty.RegisterAttached<NativeSurface, WindowBase, bool>("ClipToCard");

    public static bool GetClipToCard(WindowBase window) => window.GetValue(ClipToCardProperty);
    public static void SetClipToCard(WindowBase window, bool value) => window.SetValue(ClipToCardProperty, value);

    static NativeSurface()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Win32 hosts the tray's menu presenter in a borderless Window, outside PopupRoot styles.
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (IsTrayMenu(window)) SetClipToCard(window, true);
        });
        ClipToCardProperty.Changed.AddClassHandler<WindowBase>((window, change) =>
        {
            if (change.GetNewValue<bool>())
            {
                window.LayoutUpdated += Update;
                window.Opened += OnSurfaceOpened;
            }
            else
            {
                window.LayoutUpdated -= Update;
                window.Opened -= OnSurfaceOpened;
                Apply(window, null);
            }
        });
    }

    private readonly record struct Shape(nint Handle, PixelRect Bounds, int Diameter);
    private static readonly AttachedProperty<Shape?> AppliedProperty =
        AvaloniaProperty.RegisterAttached<NativeSurface, WindowBase, Shape?>("Applied");

    private static bool IsTrayMenu(WindowBase window) => window is Window
    {
        ShowInTaskbar: false, WindowDecorations: WindowDecorations.None, Content: MenuFlyoutPresenter
    };

    private static void OnSurfaceOpened(object? sender, EventArgs args)
    {
        if (sender is not WindowBase window) return;
        // Win32 may clear its initial region while positioning a newly shown popup.
        window.SetValue(AppliedProperty, null);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!GetClipToCard(window)) return;
            window.SetValue(AppliedProperty, null);
            Update(window, EventArgs.Empty);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private static void Update(object? sender, EventArgs args)
    {
        var window = (WindowBase)sender!;
        if (!UseOpaqueSwapChain && window.ActualTransparencyLevel != WindowTransparencyLevel.None)
        {
            Apply(window, null);
            return;
        }

        var surface = window is PopupRoot || IsTrayMenu(window) ? FindSurface(window.Content as Visual) : window;
        if (surface is null || surface.TranslatePoint(default, window) is not { } origin)
        {
            Apply(window, null);
            return;
        }

        var radius = surface switch
        {
            Border b => b.CornerRadius,
            ContentPresenter p => p.CornerRadius,
            TemplatedControl c => c.CornerRadius,
            _ => default
        };
        var scale = window.RenderScaling;
        var bounds = PixelRect.FromRect(new Rect(origin, surface.Bounds.Size), scale);
        // A non-uniform card may have square corners that must remain visible.
        var diameter = radius.IsUniform ? (int)Math.Round(2 * radius.TopLeft * scale) : 0;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        Apply(window, diameter == 0 && bounds == PixelRect.FromRect(new Rect(window.Bounds.Size), scale)
            ? null : new Shape(0, bounds, diameter));
    }

    // Only walk a single chain of presenters. Never clip a group to one of its children.
    private static Visual? FindSurface(Visual? visual)
    {
        while (visual != null)
        {
            var background = visual switch
            {
                Border b => b.Background,
                ContentPresenter p => p.Background,
                Panel p => p.Background,
                _ => null
            };
            if (background is { Opacity: > 0 } and not ISolidColorBrush { Color.A: 0 })
                return visual;
            using var children = visual.GetVisualChildren().GetEnumerator();
            if (!children.MoveNext()) return null;
            visual = children.Current;
            if (children.MoveNext()) return null;
        }
        return null;
    }

    private static void Apply(WindowBase window, Shape? shape)
    {
        if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND", Handle: not 0 } handle)
            return;
        var resolved = shape is { } value ? value with { Handle = handle.Handle } : (Shape?)null;
        if (window.GetValue(AppliedProperty) == resolved)
            return;
        nint region = 0;
        if (resolved is { Bounds: var b, Diameter: var d })
        {
            // The rounded GDI region loses the last row and column at the exclusive edge.
            region = d > 0
                ? CreateRoundRectRgn(b.X, b.Y, b.Right + 1, b.Bottom + 1, d, d)
                : CreateRectRgn(b.X, b.Y, b.Right, b.Bottom);
            if (region == 0) return;
        }
        // SetWindowRgn owns the region only on success. It can synchronously trigger layout.
        var previous = window.GetValue(AppliedProperty);
        window.SetValue(AppliedProperty, resolved);
        if (SetWindowRgn(handle.Handle, region, true) == 0)
        {
            if (region != 0) DeleteObject(region);
            window.SetValue(AppliedProperty, previous);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint region);
}
