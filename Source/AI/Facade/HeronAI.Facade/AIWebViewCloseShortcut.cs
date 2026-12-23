using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

[SupportedOSPlatform("windows")]
internal sealed class AIWebViewCloseShortcut(Action close) : IWebViewAcceleratorHandler
{
    internal static bool Matches(CoreWebView2KeyEventKind kind, uint key) =>
        kind == CoreWebView2KeyEventKind.KeyDown && key == 0x57 // W
        && IsDown(0x11) && !IsDown(0x10) && !IsDown(0x12) && !IsDown(0x5B) && !IsDown(0x5C);

    private static bool IsDown(int key) => GetKeyState(key) < 0;

    public void Invoke(IntPtr sender, IWebViewAcceleratorArgs args)
    {
        if (!Matches(args.KeyEventKind, args.VirtualKey)) return;
        args.Handled = 1;
        if ((args.KeyEventLParam & (1 << 30)) == 0) // Ignore auto-repeat even after focus moves to another WebView.
            Dispatcher.UIThread.Post(close);
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);
}

// Avalonia exposes an IUnknown pointer, not a managed WebView2 controller.
// Slots match ICoreWebView2Controller from WebView2.h.
[ComImport, Guid("4D00C0D1-9434-4EB6-8078-8697A560334F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAppWebViewController
{
    int IsVisible { get; set; }
    void _VtblGap1_2(); // Bounds
    double ZoomFactor { get; set; }
    void _VtblGap2_3(); // ZoomFactorChanged and SetBoundsAndZoomFactor
    void MoveFocus(CoreWebView2MoveFocusReason reason);
    void _VtblGap3_6(); // MoveFocusRequested, GotFocus, LostFocus
    void AddAcceleratorKeyPressed(IWebViewAcceleratorHandler handler, out long token);
    void RemoveAcceleratorKeyPressed(long token);
}

[ComImport, Guid("B29C7E28-FA79-41A8-8E44-65811C76DCB2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWebViewAcceleratorHandler
{
    void Invoke(IntPtr sender, IWebViewAcceleratorArgs args);
}

[ComImport, Guid("9F760F8A-FB79-42BE-9990-7B56900FA9C7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWebViewAcceleratorArgs
{
    CoreWebView2KeyEventKind KeyEventKind { get; }
    uint VirtualKey { get; }
    int KeyEventLParam { get; }
    void _VtblGap1_1(); // PhysicalKeyStatus
    int Handled { get; set; }
}
