using Avalonia.Threading;
using System.Text.Json;
using Avalonia.Controls;
using HeronAI.Facade;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Abstractions;
using Microsoft.Extensions.Logging;

namespace Heron.ClientFramework.AI;

/// <summary>Connects the product's two live views to the host's existing window state machine.</summary>
public sealed class AIChatWorkspace : UserControl
{
    private sealed record WindowPreferences(bool? AIWorkspace = null, bool? OtherFeatures = null);
    private readonly AIRuntime _runtime;
    private readonly IClientAppPresence _presence;
    private readonly ILogger _logger;
    private readonly IDisposable _faceRegistration;
    private AIView? _sessionPage;
    private readonly AIStartupSplash _loadingPanel;
    private readonly AINativeDock _dock;
    private WebViewLoadingPanel? _sessionLoadingPanel;
    private bool _sessionSelectionPending;
    private bool _sessionInitialized;
    private Control? _panel;
    private WindowPreferences _preferences = new();
    private bool _preferencesLoaded;
    private bool? _isAIWorkspace;
    private bool _changingWindow;
    private bool _stopping;
    private (bool Open, bool Activate)? _pendingWindowRequest;
    private int _windowRequestVersion;
    private Task _windowTask = Task.CompletedTask;
    private string? _preferenceError;
    private string? _status;
    private readonly string PreferenceFile;
    private readonly Func<string> _webStyle;
    private static readonly JsonSerializerOptions PreferenceJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    public AIView Page { get; }
    public void ConnectPluginTabs(IClientTabCatalog catalog) => _dock.ConnectPluginTabs(catalog);
    public void ConnectCommitDiff(Func<AICommitDiffInput, Control> factory) => _dock.ConnectCommitDiff(factory);
    public event Action? WindowStateChanged;
    public bool IsSideWindowOpen => _presence.IsAIChatOpen;
    public string WindowStatus => string.Join("\n", new[] { _status, _preferenceError }.Where(s => !string.IsNullOrEmpty(s)));

    public AIChatWorkspace(AIRuntime runtime, IClientAppPresence presence, ILogger logger,
        string stateRoot, Func<string> webStyle, string title = "AI", Avalonia.Media.IImage? logo = null)
    {
        PreferenceFile = Path.Combine(stateRoot, "AIChat", "window-mode.json");
        _webStyle = webStyle;
        _loadingPanel = new AIStartupSplash(title, logo) { IsHitTestVisible = false };
        _runtime = runtime;
        _presence = presence;
        _logger = logger;
        Page = new AIView(runtime, "dock", manageBrowserVisibility: false);
        _dock = new AINativeDock(runtime, Page, _loadingPanel, logger);
        _dock.SplitPageReady += page =>
        {
            _ = page.ApplyDesktopFontStyleAsync(_webStyle());
            if (_theme != null) _ = page.ApplyThemeAsync(_theme);
        };
        _ = Page.ApplyDesktopFontStyleAsync(_webStyle());
        Page.PresentationReady += OnPageReady;
        _runtime.EventReceived += OnRuntimeEvent;
        _faceRegistration = presence.RegisterAIChatFace(CreateChatPanel);
        Page.LoadStateChanged += () =>
        {
            if (_stopping) return;
            var ready = Page.IsReady && !Page.HasLoadFailed;
            NativeWebViewPageVisibility.SetContentReady(Page.Browser, ready);
            if (ready) _loadingPanel.Complete();
            else if (Page.HasLoadFailed) _loadingPanel.Fail();
            else _loadingPanel.Start();
        };
        Content = _dock;
    }

    private Control WrapLoading(AIView page, WebViewLoadingPanel panel, bool session)
    {
        panel.RevealRequested += () =>
        {
            if (!_stopping && page.IsReady && !page.HasLoadFailed)
                NativeWebViewPageVisibility.SetContentReady(page.Browser, true);
        };
        page.LoadStateChanged += () =>
        {
            if (_stopping) return;
            if (page.IsReady && !page.HasLoadFailed)
            {
                if (!session || !_sessionSelectionPending) panel.Complete();
                return;
            }
            NativeWebViewPageVisibility.SetContentReady(page.Browser, false);
            if (page.HasLoadFailed) panel.Fail();
            else panel.Start();
        };
        return new Grid { Children = { page, panel } };
    }

    private void OnPageReady()
    {
        if (_changingWindow || _stopping) return;
        _status = null;
        WindowStateChanged?.Invoke();
        if (_pendingWindowRequest != null) _windowTask = ProcessWindowRequestsAsync();
    }

    private Control CreateChatPanel()
    {
        if (_panel != null) return _panel;
        _sessionPage = new AIView(_runtime, "session", manageBrowserVisibility: false);
        _ = _sessionPage.ApplyDesktopFontStyleAsync(_webStyle());
        _sessionLoadingPanel = new WebViewLoadingPanel();
        _panel = WrapLoading(_sessionPage, _sessionLoadingPanel, session: true);
        _sessionPage.ClosePanelRequested += () =>
        {
            RememberWindowChoice(false);
            _ = RequestSideWindowAsync(false, true);
        };
        return _panel;
    }

    public Task ToggleSideWindowAsync()
    {
        var open = !(_pendingWindowRequest?.Open ?? _presence.IsAIChatOpen);
        RememberWindowChoice(open);
        return RequestSideWindowAsync(open, true);
    }

    public void ApplyPageContext(bool isAIWorkspace)
    {
        LoadPreferences();
        _isAIWorkspace = isAIWorkspace;
        var open = (isAIWorkspace ? _preferences.AIWorkspace : _preferences.OtherFeatures) ?? !isAIWorkspace;
        if (!_changingWindow && _pendingWindowRequest == null && _presence.IsAIChatOpen == open) return;
        _ = RequestSideWindowAsync(open, false);
    }

    private Task RequestSideWindowAsync(bool open, bool activate)
    {
        if (_stopping) return Task.CompletedTask;
        _pendingWindowRequest = (open, activate);
        _windowRequestVersion++;
        if (!open) _presence.Signal(AppSignal.CloseAIChat);
        if (_changingWindow) return _windowTask;
        // Selection requests wait for initial readiness and wake a reclaimed main
        // view. Waiting for PresentationReady before making the request would
        // leave a first-ever side panel blocked while the main page is hidden.
        return _windowTask = ProcessWindowRequestsAsync();
    }

    private async Task ProcessWindowRequestsAsync()
    {
        _changingWindow = true;
        try
        {
            while (!_stopping && _pendingWindowRequest is { } request)
            {
                _pendingWindowRequest = null;
                await SetSideWindowOpenAsync(request.Open, request.Activate, _windowRequestVersion);
            }
        }
        finally { _changingWindow = false; WindowStateChanged?.Invoke(); }
    }

    private async Task SetSideWindowOpenAsync(bool open, bool activate, int version)
    {
        _status = open ? "正在打开侧栏…" : "正在关闭侧栏…";
        WindowStateChanged?.Invoke();
        try
        {
            if (open)
            {
                JsonElement selection = default;
                if (!_sessionInitialized)
                {
                    selection = await Page.RequestPresentationAsync("selection");
                    if (_stopping || version != _windowRequestVersion) return;
                    _sessionSelectionPending = true;
                    CreateChatPanel();
                    NativeWebViewPageVisibility.SetContentReady(_sessionPage!.Browser, false);
                    _sessionLoadingPanel!.Start();
                }
                if (activate) _presence.Signal(AppSignal.ActivateApp);
                if (!_presence.IsAIChatOpen) _presence.Signal(AppSignal.ToggleAIChat);
                if (!_sessionInitialized)
                {
                    await _sessionPage!.RequestPresentationAsync("open", selection);
                    if (_stopping) return;
                    _sessionInitialized = true;
                    _sessionSelectionPending = false;
                    _sessionLoadingPanel!.Complete();
                }
                if (_stopping || version != _windowRequestVersion) return;
            }
            else _presence.Signal(AppSignal.CloseAIChat);
            _logger.LogInformation("AI side panel changed open={Open}", open);
        }
        catch (Exception error)
        {
            if (_stopping || version != _windowRequestVersion) return;
            _sessionSelectionPending = false;
            _sessionLoadingPanel?.Fail();
            _presence.Signal(AppSignal.CloseAIChat);
            _status = "打开侧栏失败：" + error.Message;
            _logger.LogWarning(error, "Could not open AI side panel");
        }
        finally
        {
            if (_status is "正在打开侧栏…" or "正在关闭侧栏…") _status = null;
            WindowStateChanged?.Invoke();
        }
    }

    private void LoadPreferences()
    {
        if (_preferencesLoaded) return;
        _preferencesLoaded = true;
        try
        {
            if (File.Exists(PreferenceFile))
                _preferences = JsonSerializer.Deserialize<WindowPreferences>(File.ReadAllText(PreferenceFile), PreferenceJson) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _preferenceError = "侧栏偏好读取失败，本次使用场景默认值。";
            _logger.LogWarning(error, "Could not read AI side panel preferences");
        }
    }

    private void RememberWindowChoice(bool open)
    {
        if (_stopping || _isAIWorkspace is not { } isAIWorkspace) return;
        LoadPreferences();
        _preferences = isAIWorkspace ? _preferences with { AIWorkspace = open } : _preferences with { OtherFeatures = open };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PreferenceFile)!);
            var temporary = PreferenceFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temporary, JsonSerializer.Serialize(_preferences, PreferenceJson)); File.Move(temporary, PreferenceFile, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            _preferenceError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _preferenceError = "侧栏偏好保存失败，本次会话内仍保留选择。";
            _logger.LogWarning(error, "Could not save AI side panel preferences");
        }
    }

    public async Task ReloadAsync(CancellationToken token)
    {
        _sessionInitialized = false;
        await _dock.ReloadAsync(token);
        if (_sessionPage != null) await _sessionPage.ReloadRuntimeAsync(token);
        if (!_stopping && _presence.IsAIChatOpen) await RequestSideWindowAsync(true, false);
    }

    public async Task RecreateWebViewAsync(CancellationToken token)
    {
        _sessionInitialized = false;
        await _dock.RecreateAsync(token);
        if (_sessionPage != null) await _sessionPage.RecreateBrowserAsync(token);
        if (!_stopping && _presence.IsAIChatOpen) await RequestSideWindowAsync(true, false);
    }

    public async Task<string> CaptureInputDiagnosticsAsync(CancellationToken token)
    {
        var lines = new List<string> { await Page.CaptureInputSnapshotAsync(token) };
        if (_sessionPage != null) lines.Add(await _sessionPage.CaptureInputSnapshotAsync(token));
        return string.Join(Environment.NewLine, lines);
    }

    public async Task<bool> IsSessionBeingViewedAsync(string sessionId)
    {
        if (_stopping) return true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var main = IsShowingAsync(_dock.SplitPages.FirstOrDefault(page => page.DockSessionID == sessionId) ?? Page,
            sessionId, timeout.Token);
        var side = _presence.IsAIChatOpen && _sessionPage is { } panel
            ? IsShowingAsync(panel, sessionId, timeout.Token) : Task.FromResult(false);
        var first = await Task.WhenAny(main, side);
        if (await first)
        {
            timeout.Cancel();
            return true;
        }
        return await (first == main ? side : main) || _stopping;
    }

    private static async Task<bool> IsShowingAsync(AIView page, string sessionId, CancellationToken token)
    {
        static bool ViewIsActive(AIView view) => view.IsReady && view.Browser.IsEffectivelyVisible &&
            TopLevel.GetTopLevel(view) is Window { IsActive: true, IsVisible: true, WindowState: not WindowState.Minimized };

        if (!ViewIsActive(page)) return false;
        try
        {
            var visible = await page.RequestPresentationAsync("is-session-visible", new { sessionId }, token);
            return visible.ValueKind == JsonValueKind.True && ViewIsActive(page);
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or IOException or JsonException)
        {
            // A lost or hung WebView cannot show the answer, but should not prevent the native toast.
            return false;
        }
    }

    public Task ApplyDesktopFontsAsync()
    {
        var style = _webStyle();
        return Task.WhenAll(_dock.SplitPages.Append(Page).Append(_sessionPage).OfType<AIView>()
            .Select(page => page.ApplyDesktopFontStyleAsync(style)));
    }

    private string? _theme;

    public async Task ApplyThemeAsync(string mode)
    {
        _theme = mode;
        await Task.WhenAll(_dock.SplitPages.Select(page => page.ApplyThemeAsync(mode)));
        if (_sessionPage != null) await _sessionPage.ApplyThemeAsync(mode);
    }

    public async Task OpenAutomationSessionAsync(AIChatTransferSession session, string draft, CancellationToken token)
    {
        await _windowTask;
        await Page.OpenAutomationSessionAsync(session, draft, token);
    }

    public async Task ShutdownAsync()
    {
        if (_stopping) return;
        _stopping = true;
        _runtime.EventReceived -= OnRuntimeEvent;
        _sessionLoadingPanel?.Stop();
        Page.PresentationReady -= OnPageReady;
        _sessionPage?.Dispose();
        _dock.Dispose();
        Page.Dispose();
        _presence.Signal(AppSignal.CloseAIChat);
        _faceRegistration.Dispose();
        await _windowTask;
        Content = null;
    }

    public async Task KeepRuntimeRunningAsync(CancellationToken token)
    {
        var retrySeconds = 5;
        var started = false;
        _logger.LogInformation("AI background runtime enabled");
        while (!token.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(5);
            try
            {
                var recovering = started && !_runtime.IsRunning;
                await _runtime.StartAsync(token);
                started = true;
                retrySeconds = 5;
                if (recovering)
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (!token.IsCancellationRequested)
                            await ReloadAsync(token);
                    });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                delay = TimeSpan.FromSeconds(retrySeconds);
                _logger.LogWarning("Background AI startup failed ({ErrorType}); retry in {Seconds}s",
                    error.GetType().Name, retrySeconds);
                retrySeconds = Math.Min(retrySeconds * 2, 30);
            }
            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
    }

    private void OnRuntimeEvent(JsonElement value)
    {
        if (!value.TryGetProperty("event", out var kind) || kind.ValueKind != JsonValueKind.String) return;
        if (kind.GetString() == "turn-completed" && value.TryGetProperty("sessionId", out var session) &&
            session.ValueKind == JsonValueKind.String && Guid.TryParse(session.GetString(), out _))
        {
            var id = session.GetString()!;
            var title = value.TryGetProperty("title", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString() : null;
            Dispatcher.UIThread.Post(() => _ = NotifyCompletedTurnAsync(id, title));
        }
    }

    private async Task NotifyCompletedTurnAsync(string sessionId, string? title)
    {
        if (_stopping) return;
        try
        {
            if (await IsSessionBeingViewedAsync(sessionId) || _stopping) return;
            DesktopNotificationService.Instance.Show("AI 回答完成",
                string.IsNullOrWhiteSpace(title) ? "有一条新回复" : title,
                DesktopNotificationKind.Success);
        }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Could not show AI completion notification");
        }
    }
}
