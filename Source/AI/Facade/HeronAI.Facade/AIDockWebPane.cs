using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

/// <summary>Hosts one DSH tab-only page inside the native desktop dock.</summary>
public sealed class AIDockWebPane : UserControl
{
    private readonly AIProductRuntime _runtime;
    private readonly NativeWebView _browser = new() { IsVisible = false };
    private readonly Grid _surface = new();
    private readonly string _query;
    private readonly Action? _close;
    private IAppWebViewController? _shortcutController;
    private long? _shortcutToken;
    private int _navigateGeneration;
    private bool _surfaceVisible = true;
    private bool _navigated;
    private bool _disposed;

    public AIDockWebPane(AIProductRuntime runtime, string query, Action? close = null)
    {
        _runtime = runtime;
        _query = query;
        _close = close;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        _browser.HorizontalAlignment = HorizontalAlignment.Stretch;
        _browser.VerticalAlignment = VerticalAlignment.Stretch;
        _surface.Children.Add(_browser);
        Content = _surface;
        _browser.EnvironmentRequested += OnEnvironmentRequested;
        _browser.AdapterCreated += OnAdapterCreated;
        _browser.AdapterDestroyed += OnAdapterDestroyed;
        AttachedToVisualTree += (_, _) =>
        {
            if (_disposed) return;
            _ = NavigateWhenReadyAsync();
        };
        SizeChanged += (_, _) =>
        {
            if (_disposed || _navigated || Bounds.Width <= 1 || Bounds.Height <= 1) return;
            _ = NavigateWhenReadyAsync();
        };
    }

    public NativeWebView Browser => _browser;

    public void SetSurfaceVisible(bool visible)
    {
        _surfaceVisible = visible;
        if (_disposed) return;
        _browser.IsVisible = visible && Bounds.Width > 1 && Bounds.Height > 1;
    }

    public Task ReloadAsync(CancellationToken token = default) => RecreateAsync(token);

    public async Task RecreateAsync(CancellationToken token = default)
    {
        if (_disposed) return;
        _navigateGeneration++;
        _navigated = false;
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDetached(object? sender, EventArgs args) => detached.TrySetResult();
        _browser.AdapterDestroyed += OnDetached;
        try
        {
            _browser.IsVisible = false;
            Content = null;
            await detached.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { return; }
        finally { _browser.AdapterDestroyed -= OnDetached; }
        if (_disposed) return;
        _browser.ClearValue(NativeWebView.SourceProperty);
        Content = _surface;
        await NavigateWhenReadyAsync(token);
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs args)
    {
        if (args is not WindowsWebView2EnvironmentRequestedEventArgs windows) return;
        windows.UserDataFolder = _runtime.WebViewProfileDirectory;
        Directory.CreateDirectory(windows.UserDataFolder);
    }

    private void OnAdapterCreated(object? sender, EventArgs args)
    {
        if (OperatingSystem.IsWindows()) _ = PrepareWindowsAsync();
    }

    private void OnAdapterDestroyed(object? sender, EventArgs args) => RemoveCloseShortcut();

    [SupportedOSPlatform("windows")]
    private void InstallCloseShortcut(IWindowsWebView2PlatformHandle handle)
    {
        if (_close == null || _shortcutToken.HasValue) return;
        var pointer = handle.CoreWebView2Controller;
        if (pointer == IntPtr.Zero) return;
        try
        {
            if (Marshal.GetObjectForIUnknown(pointer) is not IAppWebViewController controller) return;
            controller.AddAcceleratorKeyPressed(new AIWebViewCloseShortcut(() =>
            {
                if (!_disposed && _browser.IsEffectivelyVisible && TopLevel.GetTopLevel(this) is Window { IsActive: true }) _close();
            }), out var token);
            _shortcutController = controller;
            _shortcutToken = token;
        }
        catch (COMException) { }
        finally { Marshal.Release(pointer); }
    }

    private void RemoveCloseShortcut()
    {
        if (_shortcutToken is { } token)
            try { _shortcutController?.RemoveAcceleratorKeyPressed(token); }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        _shortcutToken = null;
        _shortcutController = null;
    }

    [SupportedOSPlatform("windows")]
    private async Task PrepareWindowsAsync()
    {
        if (_disposed) return;
        try
        {
            var uri = await BuildUriAsync();
            if (_browser.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle) return;
            InstallCloseShortcut(handle);
            var pointer = handle.CoreWebView2;
            if (pointer == IntPtr.Zero) return;
            try
            {
                var browser = CoreWebView2.CreateFromComICoreWebView2(pointer);
                await AIWebViewAuthentication.PrepareAsync(browser, uri, _runtime.Logger);
            }
            finally { Marshal.Release(pointer); }
        }
        catch (Exception error) { _runtime.Logger.LogDebug(error, "Dock tab WebView authentication skipped"); }
    }

    private async Task NavigateWhenReadyAsync(CancellationToken token = default)
    {
        var generation = ++_navigateGeneration;
        try
        {
            await WaitForLayoutAsync(token);
            if (_disposed || generation != _navigateGeneration) return;
            await NavigateAsync(token);
            if (_disposed || generation != _navigateGeneration) return;
            _navigated = true;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || generation != _navigateGeneration) return;
                _browser.IsVisible = _surfaceVisible && Bounds.Width > 1 && Bounds.Height > 1;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _runtime.Logger.LogWarning(error, "Dock tab navigation failed"); }
    }

    private async Task WaitForLayoutAsync(CancellationToken token)
    {
        for (var i = 0; i < 50; i++)
        {
            if (_disposed) return;
            if (IsAttachedToVisualTree() && Bounds.Width > 1 && Bounds.Height > 1) return;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            await Task.Delay(20, token);
        }
    }

    private bool IsAttachedToVisualTree() => VisualRoot != null;

    private async Task NavigateAsync(CancellationToken token = default)
    {
        var uri = await BuildUriAsync(token);
        if (_disposed) return;
        if (OperatingSystem.IsWindows()) await PrepareWindowsAsync();
        if (!_disposed) _browser.Navigate(uri);
    }

    private async Task<Uri> BuildUriAsync(CancellationToken token = default)
    {
        var ready = await _runtime.StartAsync(token);
        var builder = new UriBuilder(ready) { Fragment = "heron-ai-view=tab" };
        var query = builder.Query.TrimStart('?');
        builder.Query = string.IsNullOrEmpty(query) ? _query : query + "&" + _query;
        return builder.Uri;
    }

    public void DisposeBrowser()
    {
        if (_disposed) return;
        _disposed = true;
        _navigateGeneration++;
        _browser.EnvironmentRequested -= OnEnvironmentRequested;
        _browser.AdapterCreated -= OnAdapterCreated;
        _browser.AdapterDestroyed -= OnAdapterDestroyed;
        RemoveCloseShortcut();
        Content = null;
    }
}
