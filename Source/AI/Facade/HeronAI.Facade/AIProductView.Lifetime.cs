using System.Text.Json;
using Avalonia.Controls;
using Microsoft.Extensions.Logging;

namespace HeronAI.Facade;

public sealed partial class AIProductView
{
    private readonly CancellationTokenSource _browserLifetime = new();
    private bool _recreatingBrowser;
    private Task? _recreateBrowserTask;
    private string? _browserTheme;

    // The host window counts as active unless it is hidden (collapsed to tray) or minimized.
    // Switching tabs inside an open window keeps the WebView warm; only the memory usage
    // target follows the window state (see UpdateMemoryUsageTarget).
    private bool WindowActive => _ownerWindow is { IsVisible: true }
        && _ownerWindow.WindowState != Avalonia.Controls.WindowState.Minimized;

    /// <summary>Tears down and recreates the native WebView controller while keeping the running AI runtime alive.</summary>
    public Task RecreateBrowserAsync(CancellationToken token = default)
    {
        if (!_started || _disposed) return Task.CompletedTask;
        if (!OperatingSystem.IsWindows()) return ReloadRuntimeAsync(token);
        if (_recreateBrowserTask is { IsCompleted: false } inflight) return inflight.WaitAsync(token);
        var task = RecreateBrowserCoreAsync();
        _recreateBrowserTask = task;
        return task.WaitAsync(token);
    }

    private async Task RecreateBrowserCoreAsync()
    {
        await Task.Yield();
        try
        {
            if (_disposed) return;
            JsonElement? captured = null;
            if (IsReady)
            {
                try
                {
                    using var capture = CancellationTokenSource.CreateLinkedTokenSource(_browserLifetime.Token);
                    capture.CancelAfter(TimeSpan.FromSeconds(2));
                    captured = await RequestPresentationCoreAsync("capture", null, capture.Token);
                }
                catch { /* A wedged WebView may not answer capture; still proceed with controller recreation. */ }
            }
            if (_disposed) return;
            _recreatingBrowser = true;
            _readyTimeout?.Dispose();
            _readyTimeout = null;
            _presentationReady = NewReady();
            _chatPageReady = NewReady();
            var detached = NewReady();
            void OnDetached(object? sender, EventArgs args) => detached.TrySetResult();
            _browser.AdapterDestroyed += OnDetached;
            try
            {
                ClearNativeBrowserTabs();
                Content = null; // Detaching NativeWebView closes the WebView2 controller and destroys its adapter.
                await detached.Task.WaitAsync(TimeSpan.FromSeconds(5), _browserLifetime.Token);
            }
            catch (TimeoutException) { }
            finally { _browser.AdapterDestroyed -= OnDetached; }
            if (_disposed) return;
            _browser.ClearValue(NativeWebView.SourceProperty);
            _runtime.Logger.LogInformation("AI WebView controller detached for recreation ViewId={ViewId} View={View}",
                _viewId, _view ?? "workspace");

            BeginLoading();
            Content = _browserSurface;
            var uri = await _runtime.StartAsync(_browserLifetime.Token);
            if (_disposed) return;
            var refresh = new UriBuilder(uri);
            refresh.Query = refresh.Query.TrimStart('?') + (refresh.Query.Length > 0 ? "&" : "") + "heron-ai-reload=" + Guid.NewGuid().ToString("N");
            uri = refresh.Uri;
            if (_view == "session") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=session" }.Uri;
            if (_view == "dock") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=dock" }.Uri;
            await NavigateAsync(uri);
            await _presentationReady.Task.WaitAsync(TimeSpan.FromSeconds(45), _browserLifetime.Token);
            if (captured is { } state)
            {
                try { await RequestPresentationCoreAsync("restore", state, _browserLifetime.Token); }
                catch { }
            }
            if (_browserTheme != null) await ApplyThemeAsync(_browserTheme);
            _recreatingBrowser = false;
            if (_manageBrowserVisibility) _browser.IsVisible = true;
            LoadStateChanged?.Invoke();
            PresentationReady?.Invoke();
            LogStartupStage("webview-recreated");
        }
        catch (OperationCanceledException) when (_browserLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            FailLoading("webview-recreate-failed", error.GetType().Name);
            throw;
        }
        finally
        {
            _recreatingBrowser = false;
            _recreateBrowserTask = null;
        }
    }
}
