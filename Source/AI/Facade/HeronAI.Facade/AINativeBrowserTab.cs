using Rectangle = System.Drawing.Rectangle;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

/// <summary>Owns one windowed WebView2 controller and its Avalonia native child.</summary>
[SupportedOSPlatform("windows")]
internal sealed class AINativeBrowserTab(
    Func<Task<CoreWebView2Environment>> getEnvironment,
    AINativeBrowserTab.UriPolicy allowedUri,
    Action<string, string, bool, bool, bool, AINativeBrowserTab.LoadError?> publish,
    Action closeShortcut,
    bool dockHosted = false) : NativeControlHost, IDisposable
{
    private IPlatformHandle? _child;
    private IntPtr _holder;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _browser;
    private Rect? _placement;
    private Uri? _lastRequested;
    private Uri? _pending;
    private string _url = "";
    private ulong? _navigation;
    private bool _loading;
    private bool _awaitingSource;
    private bool _initializing;
    private bool _disposed;
    private LoadError? _error;

    internal delegate bool UriPolicy(string? value, out Uri? uri);
    internal sealed record LoadError(int Code, string Description);

    internal void Navigate(Uri uri)
    {
        if (_disposed) return;
        _lastRequested = uri;
        _pending = uri;
        _awaitingSource = true;
        _loading = true;
        _error = null;
        if (_browser != null) SendPendingNavigation();
        else EnsureController();
        Publish();
    }

    internal void Command(string action)
    {
        if (_disposed) return;
        try
        {
            switch (action)
            {
                case "goBack" when _browser?.CanGoBack == true: _browser.GoBack(); break;
                case "goForward" when _browser?.CanGoForward == true: _browser.GoForward(); break;
                case "reload" when _browser != null && _url.Length > 0 && _error == null: _browser.Reload(); break;
                case "reload" when _lastRequested != null: Navigate(_lastRequested); break;
                case "stop":
                    _pending = null;
                    _browser?.Stop();
                    _navigation = null;
                    _awaitingSource = false;
                    _loading = false;
                    Publish();
                    break;
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { Fail(error, "Browser command failed"); }
    }

    internal void Place(Rect? rectangle)
    {
        if (_placement != rectangle)
        {
            _placement = rectangle;
            if (rectangle is { } bounds)
            {
                Canvas.SetLeft(this, bounds.X);
                Canvas.SetTop(this, bounds.Y);
                Width = bounds.Width;
                Height = bounds.Height;
            }
        }
        UpdateVisibility();
    }

    internal void NotifyWindowPosition()
    {
        try { _controller?.NotifyParentWindowPositionChanged(); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _holder = parent.Handle;
        _child = base.CreateNativeControlCore(parent);
        EnsureController();
        return _child;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _holder = IntPtr.Zero;
        _child = null;
        CloseController();
        base.DestroyNativeControlCore(control);
    }

    protected override Avalonia.Size ArrangeOverride(Avalonia.Size finalSize)
    {
        Dispatcher.UIThread.Post(UpdateVisibility, DispatcherPriority.Loaded);
        return base.ArrangeOverride(finalSize);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (dockHosted && change.Property == IsVisibleProperty)
            UpdateVisibility();
    }

    private void EnsureController()
    {
        if (_initializing || _pending == null || _child is not { } child) return;
        _initializing = true;
        _ = CreateControllerAsync(child);
    }

    private async Task CreateControllerAsync(IPlatformHandle child)
    {
        try
        {
            await Task.Yield(); // Let Avalonia finish attaching the HWND before creating the controller.
            var environment = await getEnvironment();
            if (_disposed || _child != child) return;
            var controller = await environment.CreateCoreWebView2ControllerAsync(child.Handle);
            if (_disposed || _child != child)
            {
                controller.Close();
                return;
            }
            _controller = controller;
            controller.IsVisible = false;
            controller.AcceleratorKeyPressed += OnAcceleratorKeyPressed;
            var browser = controller.CoreWebView2;
            browser.Settings.IsWebMessageEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            _browser = browser;
            browser.NavigationStarting += OnNavigationStarting;
            browser.NavigationCompleted += OnNavigationCompleted;
            browser.SourceChanged += OnSourceChanged;
            browser.HistoryChanged += OnHistoryOrTitleChanged;
            browser.DocumentTitleChanged += OnHistoryOrTitleChanged;
            browser.NewWindowRequested += OnNewWindowRequested;
            browser.ProcessFailed += OnProcessFailed;
            SendPendingNavigation();
        }
        catch (Exception error) when (!_disposed)
        {
            CloseController();
            _pending = null;
            Fail(error, "WebView2 initialization failed");
        }
        catch (Exception) when (_disposed) { }
        finally { _initializing = false; }
    }

    private void SendPendingNavigation()
    {
        if (_browser == null || _pending is not { } target) return;
        _pending = null;
        try { _browser.Navigate(target.AbsoluteUri); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { Fail(error, "Navigation failed"); }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!allowedUri(args.Uri, out var uri))
        {
            args.Cancel = true;
            _navigation = null;
            _loading = false;
            _awaitingSource = false;
            _error = new(-1, "Navigation blocked");
            Publish();
            return;
        }
        _navigation = args.NavigationId;
        _lastRequested = uri;
        _loading = true;
        _error = null;
        Publish();
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs args)
    {
        ObserveSource();
        Publish();
    }

    private void ObserveSource()
    {
        if (_browser == null || !allowedUri(_browser.Source, out var uri)) return;
        _url = uri!.AbsoluteUri;
        _awaitingSource = false;
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_navigation != args.NavigationId) return;
        _navigation = null;
        _loading = false;
        if (args.IsSuccess || args.HttpStatusCode >= 400) ObserveSource();
        else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            _error = new((int)args.WebErrorStatus, args.WebErrorStatus.ToString());
        Publish();
    }

    private void OnHistoryOrTitleChanged(object? sender, object args) => Publish();

    private void OnAcceleratorKeyPressed(object? sender, CoreWebView2AcceleratorKeyPressedEventArgs args)
    {
        if (!AIWebViewCloseShortcut.Matches(args.KeyEventKind, args.VirtualKey)) return;
        args.Handled = true;
        if (args.PhysicalKeyStatus.WasKeyDown != 0) return;
        var controller = _controller;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && _controller == controller && IsEffectivelyVisible) closeShortcut();
        });
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (args.IsUserInitiated && allowedUri(args.Uri, out var uri))
            Dispatcher.UIThread.Post(() => Navigate(uri!));
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
        if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) CloseController();
        _navigation = null;
        _loading = false;
        _error = new((int)args.ProcessFailedKind, "WebView2 process exited");
        Publish();
    }

    private void Fail(Exception error, string description)
    {
        _loading = false;
        _error = new(error.HResult, description);
        Publish();
    }

    private void Publish()
    {
        if (_disposed) return;
        UpdateVisibility();
        try
        {
            publish(_awaitingSource ? "" : _url, _awaitingSource ? "" : _browser?.DocumentTitle ?? "", _loading,
                _browser?.CanGoBack == true, _browser?.CanGoForward == true, _error);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    private void UpdateVisibility()
    {
        // The dock owns layout and tab visibility. Only the web overlay supplies a placement.
        var shown = dockHosted ? IsVisible : _placement != null;
        var visible = !_disposed && shown && _controller != null && _url.Length > 0 && _error == null;
        if (!dockHosted && IsVisible != visible) IsVisible = visible;
        if (_controller == null) return;
        try
        {
            if (!visible)
            {
                _controller.IsVisible = false;
                return;
            }
            if (_child == null || Bounds.Width <= 0 || Bounds.Height <= 0 || !TryUpdateNativeControlPosition() ||
                !GetClientRect(_child.Handle, out var pixels)) return;
            _controller.Bounds = Rectangle.FromLTRB(pixels.Left, pixels.Top, pixels.Right, pixels.Bottom);
            if (!_controller.IsVisible)
            {
                // Avalonia's holder is a sibling of the main WebView HWND. Raise it without stealing focus.
                const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010;
                SetWindowPos(_holder, IntPtr.Zero, 0, 0, 0, 0, noSize | noMove | noActivate);
                _controller.IsVisible = true;
            }
            NotifyWindowPosition();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    private void CloseController()
    {
        var browser = _browser;
        var controller = _controller;
        _browser = null;
        _controller = null;
        try
        {
            if (browser != null)
            {
                browser.NavigationStarting -= OnNavigationStarting;
                browser.NavigationCompleted -= OnNavigationCompleted;
                browser.SourceChanged -= OnSourceChanged;
                browser.HistoryChanged -= OnHistoryOrTitleChanged;
                browser.DocumentTitleChanged -= OnHistoryOrTitleChanged;
                browser.NewWindowRequested -= OnNewWindowRequested;
                browser.ProcessFailed -= OnProcessFailed;
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
        try { if (controller != null) controller.AcceleratorKeyPressed -= OnAcceleratorKeyPressed; }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
        try { controller?.Close(); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsVisible = false;
        CloseController();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out NativeRect bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left, Top, Right, Bottom;
    }
}
