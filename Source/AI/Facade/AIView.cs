using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

/// <summary>A host-neutral WebView over HeronAI. Multiple views share one runtime and session state.</summary>
public sealed partial class AIView : UserControl
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly AIRuntime _runtime;
    private readonly NativeWebView _browser = new() { IsVisible = false };
    private readonly bool _manageBrowserVisibility;
    private readonly Stopwatch _startupClock = new();
    private readonly string _viewId = Guid.NewGuid().ToString("N")[..8];
    private readonly Stopwatch _environmentClock = new();
    private long _navigationAt;
    private bool _hasEnvironmentRequest;
    private bool _hasNavigation;
    private IDisposable? _readyTimeout;
    private readonly string? _view;
    private string? _desktopFontOrigin;
    private string? _desktopFontStyle;
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _chatTransferGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource> _chatTransfers = new(StringComparer.Ordinal);
    private TaskCompletionSource _chatPageReady = NewReady();
    private TaskCompletionSource _presentationReady = NewReady();
    private bool _navigationCompleted;
    private bool _presentationSignaled;
    private bool _started;
    private bool _disposed;
    private bool _sidebarReady;
    private bool _pendingWorkspaceRefresh;
    private CoreWebView2? _windowsBrowser;
    private Window? _ownerWindow;
    private readonly List<Visual> _visibilityAncestors = [];
    private CoreWebView2MemoryUsageTargetLevel? _memoryUsageTarget;
    private AIWebViewInputDiagnostics? _inputDiagnostics;
    private IAppWebViewController? _windowsController;
    private long? _closeShortcutToken;
    private bool _initialZoomApplied;
    private TaskCompletionSource<CoreWebView2?> _windowsBrowserReady = NewWindowsBrowserReady();

    public AIView(AIRuntime runtime, string? view = null, bool manageBrowserVisibility = true)
    {
        _runtime = runtime;
        _runtime.WorkspacesChanged += OnWorkspacesChanged;
        _view = view;
        _manageBrowserVisibility = manageBrowserVisibility;
        _browserSurface.Children.Add(_browser);
        _browserSurface.Children.Add(_nativeBrowserLayer);
        _nativeBrowserLayer.SizeChanged += (_, _) => UpdateNativeBrowserLayout();
        Content = _browserSurface;
        _browser.EnvironmentRequested += OnEnvironmentRequested;
        _browser.NewWindowRequested += OnNewWindowRequested;
        _browser.WebMessageReceived += OnWebMessageReceived;
        _browser.NavigationStarted += OnNavigationStarted;
        _browser.NavigationCompleted += OnNavigationCompleted;
        _browser.AdapterCreated += OnAdapterCreated;
        _browser.AdapterDestroyed += OnAdapterDestroyed;
        _browser.PropertyChanged += OnVisibilityPropertyChanged;
        AttachedToVisualTree += (_, _) =>
        {
            SetOwnerWindow(TopLevel.GetTopLevel(this) as Window);
            if (_started) return;
            _started = true;
            _ = NavigateWhenReadyAsync();
        };
        DetachedFromVisualTree += (_, _) => SetOwnerWindow(null);
    }

    private void SetOwnerWindow(Window? window)
    {
        if (_ownerWindow != null)
        {
            _ownerWindow.PropertyChanged -= OnOwnerWindowPropertyChanged;
            _ownerWindow.ScalingChanged -= OnNativeBrowserScalingChanged;
            _ownerWindow.PositionChanged -= OnNativeBrowserWindowMoved;
        }
        foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged -= OnVisibilityPropertyChanged;
        _visibilityAncestors.Clear();
        _ownerWindow = window;
        if (_ownerWindow != null)
        {
            _ownerWindow.PropertyChanged += OnOwnerWindowPropertyChanged;
            _ownerWindow.ScalingChanged += OnNativeBrowserScalingChanged;
            _ownerWindow.PositionChanged += OnNativeBrowserWindowMoved;
            _visibilityAncestors.AddRange(_browser.GetVisualAncestors());
            foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged += OnVisibilityPropertyChanged;
        }
        else ClearNativeBrowserTabs();
        UpdateMemoryUsageTarget();
    }

    private void OnVisibilityPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty)
            UpdateNativeBrowserLayout();
    }

    private void OnOwnerWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Window.WindowStateProperty || args.Property == IsVisibleProperty)
        {
            UpdateNativeBrowserLayout();
            UpdateMemoryUsageTarget();
        }
    }

    private void UpdateMemoryUsageTarget()
    {
        if (!OperatingSystem.IsWindows() || _windowsBrowser == null || _disposed) return;
        var target = WindowActive ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
        if (_memoryUsageTarget == target) return;
        try
        {
            _windowsBrowser.MemoryUsageTargetLevel = target;
            _memoryUsageTarget = target;
            _runtime.Logger.LogInformation("AI WebView memory target ViewId={ViewId} View={View} Target={Target}",
                _viewId, _view ?? "workspace", target);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            _runtime.Logger.LogWarning("AI WebView memory target failed ViewId={ViewId} ErrorType={ErrorType}",
                _viewId, error.GetType().Name);
        }
    }

    public NativeWebView Browser => _browser;
    public bool IsReady => !_recreatingBrowser && _presentationReady.Task.IsCompletedSuccessfully;
    public event Action? PresentationReady;
    public event Action? ClosePanelRequested;
    public event Action<AIDockOpenRequest>? DockOpenRequested;
    public event Action? DockCloseRequested;
    public event Action? DockConversationRequested;
    public event Action<string?>? DockSessionChanged;
    public event Action<JsonElement>? DockTabsChanged;
    public event Action? DockSessionPresentationChanged;
    public string? DockSessionID { get; private set; }
    public string? DockSessionTitle { get; private set; }
    public string? DockSessionProvider { get; private set; }
    private bool DesktopHosted => _view is "hosted" or "dock";
    public event Action<JsonElement>? SidebarChanged;
    public event Action? LoadStateChanged;
    public bool HasLoadFailed { get; private set; }

    private async Task NavigateWhenReadyAsync()
    {
        BeginLoading();
        try
        {
            var waitStarted = Stopwatch.GetTimestamp();
            var uri = await _runtime.StartAsync();
            if (_disposed) return;
            LogStartupStage("runtime-available", (long)Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);
            if (_view == "session") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=session" }.Uri;
            if (_view == "dock") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=dock" }.Uri;
            await NavigateAsync(uri);
        }
        catch (Exception error) { FailLoading("runtime-failed", error.GetType().Name); }
    }

    public async Task<JsonElement> RequestPresentationAsync(string action, object? value = null, CancellationToken token = default)
    {
        if (_recreateBrowserTask != null) await _recreateBrowserTask.WaitAsync(token);
        return await RequestPresentationCoreAsync(action, value, token);
    }

    private async Task<JsonElement> RequestPresentationCoreAsync(string action, object? value, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        while (!_presentationReady.Task.IsCompletedSuccessfully)
            await _presentationReady.Task.WaitAsync(timeout.Token);
        var id = Guid.NewGuid().ToString("N");
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(id, pending);
        try
        {
            var request = JsonSerializer.Serialize(new { id, action, value }, WebJson);
            await _browser.InvokeScript($"window.heronAIPresentation.request({request})").WaitAsync(timeout.Token);
            return await pending.Task.WaitAsync(timeout.Token);
        }
        finally { _pending.Remove(id); }
    }

    public bool OpenCodexDock()
    {
        if (_view != "dock" || DockOpenRequested == null) return false;
        DockOpenRequested.Invoke(new AIDockOpenRequest("codex-history", null, null, null, null, null, null));
        return true;
    }

    public async Task OpenSessionAsync(string sessionId, CancellationToken token = default)
    {
        await RequestPresentationAsync("open", new { sessionId }, token);
    }

    public async Task ReloadRuntimeAsync(CancellationToken token = default)
    {
        // An unopened view will navigate to the current runtime on first attach.
        if (!_started || _disposed) return;
        if (_recreateBrowserTask != null) await _recreateBrowserTask.WaitAsync(token);
        BeginLoading();
        try
        {
            var waitStarted = Stopwatch.GetTimestamp();
            var uri = await _runtime.StartAsync(token);
            if (_disposed) return;
            LogStartupStage("runtime-available", (long)Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);
            // Manual hot reload keeps the port and host token; force an actual document navigation too.
            var refresh = new UriBuilder(uri);
            refresh.Query = refresh.Query.TrimStart('?') + (refresh.Query.Length > 0 ? "&" : "") + "heron-ai-reload=" + Guid.NewGuid().ToString("N");
            uri = refresh.Uri;
            if (_view == "session") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=session" }.Uri;
            if (_view == "dock") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=dock" }.Uri;
            await NavigateAsync(uri);
        }
        catch (Exception error)
        {
            FailLoading("runtime-failed", error.GetType().Name);
            throw;
        }
    }

    /// <summary>Captures a live Win32 + WebView2 input snapshot for this view and logs it at Information level.</summary>
    public async Task<string> CaptureInputSnapshotAsync(CancellationToken token = default)
    {
        var label = _view ?? "workspace";
        if (_disposed) return $"[{label}/{_viewId}] disposed";
        if (!OperatingSystem.IsWindows()) return $"[{label}/{_viewId}] unsupported-os";
        if (_inputDiagnostics == null) return $"[{label}/{_viewId}] diagnostics-not-attached";
        return await _inputDiagnostics.CaptureNowAsync(token);
    }

    private async Task NavigateAsync(Uri uri)
    {
        if (OperatingSystem.IsWindows())
        {
            var browser = await _windowsBrowserReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (_disposed) return;
            if (browser != null) await AIWebViewAuthentication.PrepareAsync(browser, uri, _runtime.Logger);
            if (browser != null) await PrepareNativeBrowserBridgeAsync(browser, uri);
            if (_inputDiagnostics != null) await _inputDiagnostics.PrepareAsync();
        }
        if (_view == "hosted") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=hosted" }.Uri;
        if (_view == "dock") uri = new UriBuilder(uri) { Fragment = "heron-ai-view=dock" }.Uri;
        if (_view == "session" && ClosePanelRequested != null)
            uri = new UriBuilder(uri) { Query = uri.Query.TrimStart('?') + "&sidePanel=1" }.Uri;
        _desktopFontOrigin = uri.GetLeftPart(UriPartial.Authority);
        if (!_disposed) _browser.Navigate(uri);
    }

    private static TaskCompletionSource<CoreWebView2?> NewWindowsBrowserReady() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task OpenAutomationSessionAsync(AIChatTransferSession session, string draft, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(60));
        var cancellationToken = lifetime.Token;
        var acquired = false;
        var id = Guid.NewGuid().ToString("N");
        try
        {
            if (_recreateBrowserTask != null) await _recreateBrowserTask.WaitAsync(cancellationToken);
            await _chatTransferGate.WaitAsync(cancellationToken);
            acquired = true;
            if (_view == "dock") await _presentationReady.Task.WaitAsync(cancellationToken);
            await _chatPageReady.Task.WaitAsync(cancellationToken);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _chatTransfers.Add(id, completion);
            var request = JsonSerializer.Serialize(new
            {
                id, provider = session.Provider, sessionId = session.SessionId,
                workspace = session.Workspace, model = session.Model, title = session.Title, draft
            }, WebJson);
            await _browser.InvokeScript($"window.heronAIOpenAutomationSession({request})").WaitAsync(cancellationToken);
            await completion.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("AI automation chat transfer exceeded 60 seconds.");
        }
        finally
        {
            _chatTransfers.Remove(id);
            try { await _browser.InvokeScript($"window.heronAICancelAutomationSession('{id}')").WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { }
            if (acquired) _chatTransferGate.Release();
        }
    }
    private void OnWorkspacesChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
    {
        if (_disposed) return;
        _pendingWorkspaceRefresh = !IsReady;
        if (_pendingWorkspaceRefresh) return;
        try { await _browser.InvokeScript("window.dispatchEvent(new CustomEvent('heron-workspaces-changed',{detail:" + _runtime.SessionSchedules + "}))"); }
        catch (Exception error) { _runtime.Logger.LogDebug(error, "Workspace refresh interrupted"); }
    });

    public Task ApplyDesktopFontStyleAsync(string style)
    {
        _desktopFontStyle = style;
        return UpdateDesktopFontsAsync();
    }

    private async Task UpdateDesktopFontsAsync()
    {
        if (_disposed || !_presentationReady.Task.IsCompletedSuccessfully ||
            _desktopFontOrigin == null || _desktopFontStyle == null) return;
        try
        {
            await _browser.InvokeScript("(() => { if (location.origin !== " + JsonSerializer.Serialize(_desktopFontOrigin) +
                ") return; let el = document.getElementById('heron-desktop-fonts'); " +
                "if (!el) { el = document.createElement('style'); el.id = 'heron-desktop-fonts'; document.head.append(el); } " +
                "el.textContent = " + JsonSerializer.Serialize(_desktopFontStyle) + "; })()");
        }
        catch (Exception error) { _runtime.Logger.LogDebug(error, "Desktop font appearance could not be applied to this WebView"); }
    }

    public async Task ApplyThemeAsync(string mode)
    {
        if (mode is not ("light" or "dark")) return;
        _browserTheme = mode;
        try { await _browser.InvokeScript($"window.postMessage('heron-ai-theme:{mode}','*')"); }
        catch { }
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs args)
    {
        _environmentClock.Restart();
        _hasEnvironmentRequest = true;
        LogStartupStage("webview-environment-requested");
        if (args is not WindowsWebView2EnvironmentRequestedEventArgs windows) return;
        windows.UserDataFolder = _runtime.WebViewProfileDirectory;
        Directory.CreateDirectory(windows.UserDataFolder);
    }

    private async void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs args)
    {
        // WebView2 denies every new window the app does not claim. Handle first so an
        // unclaimed request (or one whose URI fails validation) is never a silent no-op.
        args.Handled = true;
        if (args.Request is not { IsAbsoluteUri: true, Scheme: "http" or "https" } uri)
        {
            ReportBrowserDiagnostic("popup-skipped", $"reason={(args.Request == null ? "uri-absent" : "unsupported-scheme")}");
            return;
        }
        ReportBrowserDiagnostic("popup-requested", $"scheme={uri.Scheme} loopback={uri.IsLoopback}");
        try
        {
            await _runtime.OpenExternalUrlAsync(uri, _viewId, _view ?? "workspace");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            ReportBrowserDiagnostic("webview-fallback-failed", $"errorType={error.GetType().Name} hresult={error.HResult}");
        }
    }

    private void ReportBrowserDiagnostic(string stage, string detail) =>
        _runtime.ReportBrowserDiagnostic(_viewId, _view ?? "workspace", stage, detail);

    private void OnWindowsNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        // Observe the native event independently of Avalonia's adapter; never claim it here.
        var scheme = Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "about"
            ? uri.Scheme : "other";
        ReportBrowserDiagnostic("native-popup-requested", $"scheme={scheme} userInitiated={args.IsUserInitiated} handled={args.Handled}");
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs args)
    {
        ClearNativeBrowserTabs();
        if (IsReady || HasLoadFailed) BeginLoading();
        _navigationAt = _startupClock.ElapsedMilliseconds;
        _hasNavigation = true;
        LogStartupStage("navigation-started");
        ResetPageReadiness();
        foreach (var pending in _pending.Values) pending.TrySetException(new IOException("HeronAI page navigated during a session-view request."));
        foreach (var pending in _chatTransfers.Values) pending.TrySetException(new IOException("HeronAI page navigated during an automation chat transfer."));
    }

    private void OnAdapterCreated(object? sender, EventArgs args)
    {
        LogStartupStage("webview-adapter-created", _hasEnvironmentRequest
            ? _environmentClock.ElapsedMilliseconds : null);
        if (OperatingSystem.IsWindows()) AttachWindowsNavigationDiagnostics();
    }

    [SupportedOSPlatform("windows")]
    private void AttachWindowsNavigationDiagnostics()
    {
        if (_browser.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle)
        {
            _windowsBrowserReady.TrySetResult(null);
            return;
        }
        var controllerPointer = handle.CoreWebView2Controller;
        if (controllerPointer != IntPtr.Zero)
        {
            try
            {
                _windowsController = Marshal.GetObjectForIUnknown(controllerPointer) as IAppWebViewController;
                _initialZoomApplied = false;
            }
            catch (Exception error) when (error is COMException or InvalidCastException) { }
            finally { Marshal.Release(controllerPointer); }
        }
        var pointer = handle.CoreWebView2;
        try
        {
            _windowsBrowser = CoreWebView2.CreateFromComICoreWebView2(pointer);
            UpdateMemoryUsageTarget();
            _windowsBrowser.NavigationCompleted += OnWindowsNavigationCompleted;
            _windowsBrowser.NewWindowRequested += OnWindowsNewWindowRequested;
            _windowsBrowser.WebMessageReceived += OnNativeBrowserMessage;
            var browser = _windowsBrowser;
            if (_windowsController is { } controller)
            {
                try
                {
                    controller.AddAcceleratorKeyPressed(new AIWebViewCloseShortcut(() => PublishCloseTab(browser, null)), out var token);
                    _closeShortcutToken = token;
                }
                catch (COMException error)
                {
                    _runtime.Logger.LogDebug("AI WebView close shortcut unavailable HResult={HResult}", error.HResult);
                }
            }
            _inputDiagnostics = new AIWebViewInputDiagnostics(_windowsBrowser, _browser, _runtime.Logger, _viewId, _view ?? "workspace",
                () => _windowsController is { } viewController ? viewController.IsVisible != 0 : null);
            _windowsBrowserReady.TrySetResult(_windowsBrowser);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            _runtime.Logger.LogWarning("AI WebView navigation diagnostics unavailable ErrorType={ErrorType}", error.GetType().Name);
            _windowsBrowserReady.TrySetResult(null);
        }
        finally { if (pointer != IntPtr.Zero) Marshal.Release(pointer); }
    }

    [SupportedOSPlatform("windows")]
    private void ApplyInitial4KZoom()
    {
        if (_initialZoomApplied || _windowsController is not { } zoom || _ownerWindow is not { } window) return;
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen == null) return;
        _initialZoomApplied = true;
        try
        {
            var before = zoom.ZoomFactor;
            if (Math.Max(screen.Bounds.Width, screen.Bounds.Height) >= 3840 && Math.Abs(before - 1.0) < 0.001)
                zoom.ZoomFactor = 1.25;
            _runtime.Logger.LogInformation("AI WebView initial zoom View={View} Screen={Width}x{Height} Scaling={Scaling} RenderScaling={RenderScaling} Before={Before} After={After}",
                _view ?? "workspace", screen.Bounds.Width, screen.Bounds.Height, screen.Scaling, window.RenderScaling, before, zoom.ZoomFactor);
        }
        catch (COMException error)
        {
            _runtime.Logger.LogWarning("AI WebView initial zoom failed HResult={HResult}", error.HResult);
        }
    }

    private void OnWindowsNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
            _runtime.Logger.LogWarning("AI WebView navigation failed View={View} Status={Status} HttpStatus={HttpStatus}",
                _view ?? "workspace", args.WebErrorStatus, args.HttpStatusCode);
    }

    private void OnAdapterDestroyed(object? sender, EventArgs args)
    {
        if (!_disposed) ResetPageReadiness();
        if (OperatingSystem.IsWindows()) _inputDiagnostics?.Dispose();
        _inputDiagnostics = null;
        if (_closeShortcutToken is { } token)
        {
            try { _windowsController?.RemoveAcceleratorKeyPressed(token); }
            catch (COMException) { }
            _closeShortcutToken = null;
        }
        _windowsController = null;
        _initialZoomApplied = false;
        var browser = _windowsBrowser;
        ClearNativeBrowserTabs();
        _nativeBrowserOrigin = null;
        _nativeBrowserScriptId = null;
        _windowsBrowser = null;
        _memoryUsageTarget = null;
        if (_disposed) _windowsBrowserReady.TrySetCanceled();
        else
        {
            _windowsBrowserReady.TrySetResult(null);
            _windowsBrowserReady = NewWindowsBrowserReady();
        }
        if (browser == null) return;
        try
        {
            browser.NavigationCompleted -= OnWindowsNavigationCompleted;
            browser.NewWindowRequested -= OnWindowsNewWindowRequested;
            if (OperatingSystem.IsWindows()) browser.WebMessageReceived -= OnNativeBrowserMessage;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs args)
    {
        if (_disposed) return;
        LogStartupStage(args.IsSuccess ? "navigation-completed" : "navigation-failed",
            _hasNavigation ? _startupClock.ElapsedMilliseconds - _navigationAt : null);
        if (!args.IsSuccess)
        {
            FailLoading("navigation-failed");
            return;
        }
        _navigationCompleted = true;
        if (OperatingSystem.IsWindows()) ApplyInitial4KZoom();
        CompletePresentationIfReady();
    }

    private void ResetPageReadiness()
    {
        _navigationCompleted = _presentationSignaled = false;
        if (_presentationReady.Task.IsCompleted) _presentationReady = NewReady();
        if (_chatPageReady.Task.IsCompleted) _chatPageReady = NewReady();
    }

    private void CompletePresentationIfReady()
    {
        // The page may post its ready message before the native adapter accepts scripts.
        if (!_navigationCompleted || !_presentationSignaled || !_presentationReady.TrySetResult()) return;
        LogStartupStage("presentation-ready", _hasNavigation ? _startupClock.ElapsedMilliseconds - _navigationAt : null);
        _readyTimeout?.Dispose();
        _readyTimeout = null;
        HasLoadFailed = false;
        _ = UpdateDesktopFontsAsync();
        if (_pendingWorkspaceRefresh || _runtime.SessionSchedules != "{}") OnWorkspacesChanged();
        if (_recreatingBrowser) return;
        if (_manageBrowserVisibility) _browser.IsVisible = true;
        LoadStateChanged?.Invoke();
        PresentationReady?.Invoke();
    }

    private void BeginLoading()
    {
        if (_disposed) return;
        _startupClock.Restart();
        _sidebarReady = false;
        _hasNavigation = false;
        HasLoadFailed = false;
        ResetPageReadiness();
        if (_manageBrowserVisibility) _browser.IsVisible = false;
        _readyTimeout?.Dispose();
        _readyTimeout = DispatcherTimer.RunOnce(() => FailLoading("presentation-timeout"), TimeSpan.FromSeconds(45));
        LogStartupStage("view-loading");
        LoadStateChanged?.Invoke();
    }

    private void FailLoading(string stage, string? errorType = null)
    {
        if (_disposed || HasLoadFailed) return;
        _readyTimeout?.Dispose();
        _readyTimeout = null;
        HasLoadFailed = true;
        _runtime.Logger.LogWarning("AI startup ViewId={ViewId} View={View} Stage={Stage} ElapsedMs={ElapsedMs} ErrorType={ErrorType}",
            _viewId, _view ?? "workspace", stage, _startupClock.ElapsedMilliseconds, errorType);
        LoadStateChanged?.Invoke();
    }

    private void LogStartupStage(string stage, long? stageElapsedMs = null) => _runtime.Logger.LogInformation(
        "AI startup ViewId={ViewId} View={View} Stage={Stage} ElapsedMs={ElapsedMs} StageElapsedMs={StageElapsedMs}",
        _viewId, _view ?? "workspace", stage, _startupClock.ElapsedMilliseconds, stageElapsedMs);

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs args)
    {
        if (_disposed || string.IsNullOrWhiteSpace(args.Body)) return;
        try
        {
            using var body = JsonDocument.Parse(args.Body);
            using var message = body.RootElement.ValueKind == JsonValueKind.String
                ? JsonDocument.Parse(body.RootElement.GetString()!) : JsonDocument.Parse(args.Body);
            var root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("event", out var eventType) || eventType.ValueKind != JsonValueKind.String) return;
            switch (eventType.GetString())
            {
                case "heron-ai-close-panel" when _view == "session":
                    ClosePanelRequested?.Invoke();
                    break;
                case "heron-ai-external-link-click":
                    var scheme = root.TryGetProperty("scheme", out var linkScheme) && linkScheme.ValueKind == JsonValueKind.String
                        && linkScheme.GetString() is "http" or "https" ? linkScheme.GetString() : "other";
                    ReportBrowserDiagnostic("link-click", $"scheme={scheme} targetBlank={root.TryGetProperty("targetBlank", out var blank) && blank.ValueKind == JsonValueKind.True} trusted={root.TryGetProperty("trusted", out var trusted) && trusted.ValueKind == JsonValueKind.True} prevented={root.TryGetProperty("prevented", out var prevented) && prevented.ValueKind == JsonValueKind.True}");
                    break;
                case "heron-ai-fleets-changed":
                    _runtime.NotifySessionsChanged();
                    break;
                case "heron-ai-sidebar" when DesktopHosted:
                    SidebarChanged?.Invoke(root.GetProperty("catalog").Clone());
                    if (!_sidebarReady)
                    {
                        _sidebarReady = true;
                        LogStartupStage("sidebar-ready");
                    }
                    break;
                case "heron-ai-chat-ready":
                    if (!_chatPageReady.Task.IsCompleted) LogStartupStage("chat-ready");
                    _chatPageReady.TrySetResult();
                    break;
                case "heron-ai-chat-transfer-result":
                    if (root.TryGetProperty("id", out var transferId) && transferId.ValueKind == JsonValueKind.String &&
                        _chatTransfers.TryGetValue(transferId.GetString() ?? "", out var transfer))
                    {
                        if (root.TryGetProperty("ok", out var success) && success.ValueKind == JsonValueKind.True) transfer.TrySetResult();
                        else transfer.TrySetException(new InvalidOperationException(root.TryGetProperty("error", out var error) ? error.GetString() ?? "Automation transfer failed." : "Automation transfer failed."));
                    }
                    break;
                case "heron-ai-presentation-ready":
                    _presentationSignaled = true;
                    CompletePresentationIfReady();
                    break;
                case "heron-ai-presentation-result":
                    if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                        !_pending.TryGetValue(id.GetString() ?? "", out var completion)) return;
                    if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && root.TryGetProperty("value", out var result))
                        completion.TrySetResult(result.Clone());
                    else completion.TrySetException(new InvalidOperationException("HeronAI presentation request failed."));
                    break;
                case "heron-ai-dock-open" when _view == "dock":
                    if (TryReadDockOpen(root, out var dockOpen)) DockOpenRequested?.Invoke(dockOpen);
                    break;
                case "heron-ai-dock-reveal" when _view == "dock":
                    if (DockSessionID != null && ReadString(root, "sessionId") == DockSessionID)
                        DockConversationRequested?.Invoke();
                    break;
                case "heron-ai-dock-tabs" when _view == "dock":
                    if (root.TryGetProperty("tabs", out var tabs) && tabs.ValueKind == JsonValueKind.Array)
                        DockTabsChanged?.Invoke(tabs.Clone());
                    break;
                case "heron-ai-dock-session" when _view == "dock":
                    if (!root.TryGetProperty("sessionId", out var dockID)) break;
                    var sessionID = dockID.ValueKind == JsonValueKind.String ? dockID.GetString() : null;
                    if (sessionID is { Length: > 256 }) break;
                    var title = ReadString(root, "title") is { Length: > 0 and <= 256 } label ? label : null;
                    var provider = ReadString(root, "provider") is { Length: > 0 and <= 64 } route ? route : null;
                    var sessionChanged = sessionID != DockSessionID;
                    var headerChanged = DockSessionTitle != title || DockSessionProvider != provider;
                    DockSessionTitle = title;
                    DockSessionProvider = provider;
                    DockSessionID = sessionID;
                    if (sessionChanged) DockSessionChanged?.Invoke(sessionID);
                    if (sessionChanged || headerChanged) DockSessionPresentationChanged?.Invoke();
                    break;
                case "heron-ai-workbench-layout-load":
                    if (root.TryGetProperty("id", out var loadId) && loadId.ValueKind == JsonValueKind.String)
                        ReplyWorkbenchLayout(loadId.GetString()!, true, _runtime.WorkbenchLayoutStore.Load());
                    break;
                case "heron-ai-workbench-layout-save":
                    if (root.TryGetProperty("id", out var saveId) && saveId.ValueKind == JsonValueKind.String &&
                        root.TryGetProperty("payload", out var layoutPayload))
                        ReplyWorkbenchLayout(saveId.GetString()!, _runtime.WorkbenchLayoutStore.Save(layoutPayload), null);
                    break;
            }
        }
        catch (JsonException) { }
    }

    private static bool TryReadDockOpen(JsonElement root, out AIDockOpenRequest request)
    {
        request = null!;
        static string? Text(JsonElement value, string name, int max)
        {
            if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return null;
            var text = property.GetString();
            return text is { Length: > 0 } && text.Length <= max ? text : null;
        }
        var type = Text(root, "type", 128);
        if (type == null) return false;
        int? line = root.TryGetProperty("line", out var lineValue) && lineValue.ValueKind == JsonValueKind.Number &&
            lineValue.TryGetInt32(out var number) && number > 0 ? number : null;
        request = new AIDockOpenRequest(type, Text(root, "title", 256), Text(root, "path", 4096),
            Text(root, "url", 4096), Text(root, "id", 512), Text(root, "sessionId", 128), line);
        return true;
    }

    private void ReplyWorkbenchLayout(string id, bool ok, string? rawJson)
    {
        if (_disposed) return;
        string serialized;
        if (rawJson == null)
        {
            serialized = JsonSerializer.Serialize(new { @event = "heron-ai-workbench-layout-response", id, ok }, WebJson);
        }
        else
        {
            using var parsed = JsonDocument.Parse(rawJson);
            serialized = JsonSerializer.Serialize(new
            {
                @event = "heron-ai-workbench-layout-response",
                id,
                ok,
                payload = parsed.RootElement,
            }, WebJson);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (!_disposed)
                        await _browser.InvokeScript($"window.postMessage({serialized},'*')");
                });
            }
            catch { }
        });
    }

    private static TaskCompletionSource NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtime.WorkspacesChanged -= OnWorkspacesChanged;
        _browserLifetime.Cancel();
        _browserLifetime.Dispose();
        _readyTimeout?.Dispose();
        SetOwnerWindow(null);
        _browser.PropertyChanged -= OnVisibilityPropertyChanged;
        _browser.EnvironmentRequested -= OnEnvironmentRequested;
        _browser.NewWindowRequested -= OnNewWindowRequested;
        _browser.WebMessageReceived -= OnWebMessageReceived;
        _browser.NavigationStarted -= OnNavigationStarted;
        _browser.NavigationCompleted -= OnNavigationCompleted;
        _browser.AdapterCreated -= OnAdapterCreated;
        _browser.AdapterDestroyed -= OnAdapterDestroyed;
        OnAdapterDestroyed(this, EventArgs.Empty);
        _presentationReady.TrySetCanceled();
        foreach (var pending in _pending.Values) pending.TrySetCanceled();
        foreach (var pending in _chatTransfers.Values) pending.TrySetCanceled();
        _chatTransferGate.Dispose();
        _pending.Clear();
    }
}
