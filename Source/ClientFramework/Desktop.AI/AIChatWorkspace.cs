using Avalonia;
using Avalonia.Threading;
using Heron.ClientFramework.Shell;
using System.Text.Json;
using Avalonia.Controls;
using HeronAI.Facade;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Abstractions;
using Microsoft.Extensions.Logging;

namespace Heron.ClientFramework.AI;

/// <summary>Hosts the main workspace and its optional session panel in a single shell.</summary>
public sealed class AIChatWorkspace : UserControl
{
    private sealed record PanelPreferences(bool? AIWorkspace = null, bool? OtherFeatures = null);
    private readonly AIRuntime _runtime;
    private ShellWindow? _panelHost;
    private readonly ILogger _logger;
    private AIView? _sessionPage;
    private readonly AIStartupSplash _loadingPanel;
    private readonly AINativeDock _dock;
    private WebViewLoadingPanel? _sessionLoadingPanel;
    private bool _sessionSelectionPending;
    private bool _sessionInitialized;
    private Control? _panel;
    private PanelPreferences _preferences = new();
    private bool _preferencesLoaded;
    private bool? _isAIWorkspace;
    private bool _changingPanel;
    private bool _stopping;
    private bool? _pendingPanelRequest;
    private int _panelRequestVersion;
    private Task _panelTask = Task.CompletedTask;
    private string? _preferenceError;
    private string? _status;
    private readonly string PreferenceFile;
    private readonly Func<string> _webStyle;
    private static readonly JsonSerializerOptions PreferenceJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    public AIView Page { get; }
    public void ConnectPluginTabs(IClientTabCatalog catalog) => _dock.ConnectPluginTabs(catalog);
    public void ConnectCommitDiff(Func<AICommitDiffInput, Control> factory) => _dock.ConnectCommitDiff(factory);
    public event Action? PanelStateChanged;
    public bool IsSidePanelOpen => _panel != null && _panelHost?.IsSidePanelOpen(_panel) == true;
#if DEBUG
    public bool CanReloadForDevelopment => !_changingPanel && _pendingPanelRequest == null &&
        _panelTask.IsCompleted && !IsSidePanelOpen && _dock.CanReloadForDevelopment &&
        (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.Windows.All(Heron.ClientControls.ViewHotReload.CanRefresh));
#endif
    public string PanelStatus => string.Join("\n", new[] { _status, _preferenceError }.Where(s => !string.IsNullOrEmpty(s)));

    public AIChatWorkspace(AIRuntime runtime, ILogger logger,
        string stateRoot, Func<string> webStyle, string title = "AI", Avalonia.Media.IImage? logo = null)
    {
        PreferenceFile = Path.Combine(stateRoot, "AIChat", "window-mode.json");
        _webStyle = webStyle;
        _loadingPanel = new AIStartupSplash(title, logo) { IsHitTestVisible = false };
        _runtime = runtime;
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
        if (_changingPanel || _stopping) return;
        _status = null;
        PanelStateChanged?.Invoke();
        if (_pendingPanelRequest != null) _panelTask = ProcessPanelRequestsAsync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_pendingPanelRequest != null && !_changingPanel && !_stopping)
            _panelTask = ProcessPanelRequestsAsync();
    }

    private void HidePanel(bool release = false)
    {
        if (_panel != null) _panelHost?.HideSidePanel(_panel, release);
        if (release) _panelHost = null;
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
            RememberPanelChoice(false);
            _ = RequestSidePanelAsync(false);
        };
        return _panel;
    }

    public Task ToggleSidePanelAsync()
    {
        var open = !(_pendingPanelRequest ?? IsSidePanelOpen);
        RememberPanelChoice(open);
        return RequestSidePanelAsync(open);
    }

    public void ApplyPageContext(bool? isAIWorkspace)
    {
        if (isAIWorkspace == null)
        {
            _isAIWorkspace = null;
            if (IsSidePanelOpen || _changingPanel || _pendingPanelRequest == true)
                _ = RequestSidePanelAsync(false);
            return;
        }
        LoadPreferences();
        _isAIWorkspace = isAIWorkspace;
        var open = (isAIWorkspace.Value ? _preferences.AIWorkspace : _preferences.OtherFeatures) ?? !isAIWorkspace.Value;
        if (!_changingPanel && _pendingPanelRequest == null && IsSidePanelOpen == open) return;
        _ = RequestSidePanelAsync(open);
    }

    private Task RequestSidePanelAsync(bool open)
    {
        if (_stopping) return Task.CompletedTask;
        _pendingPanelRequest = open;
        _panelRequestVersion++;
        if (!open) HidePanel();
        if (_changingPanel || (open && TopLevel.GetTopLevel(this) == null)) return _panelTask;
        // Selection requests wait for initial readiness and wake a reclaimed main
        // view. Waiting for PresentationReady before making the request would
        // leave a first-ever side panel blocked while the main page is hidden.
        return _panelTask = ProcessPanelRequestsAsync();
    }

    private async Task ProcessPanelRequestsAsync()
    {
        _changingPanel = true;
        try
        {
            while (!_stopping && _pendingPanelRequest is { } request)
            {
                _pendingPanelRequest = null;
                await SetSidePanelOpenAsync(request, _panelRequestVersion);
            }
        }
        finally { _changingPanel = false; PanelStateChanged?.Invoke(); }
    }

    private async Task SetSidePanelOpenAsync(bool open, int version)
    {
        _status = open ? "正在打开侧栏…" : "正在关闭侧栏…";
        PanelStateChanged?.Invoke();
        try
        {
            if (open)
            {
                JsonElement selection = default;
                if (!_sessionInitialized)
                {
                    selection = await Page.RequestPresentationAsync("selection");
                    if (_stopping || version != _panelRequestVersion) return;
                    _sessionSelectionPending = true;
                    CreateChatPanel();
                    NativeWebViewPageVisibility.SetContentReady(_sessionPage!.Browser, false);
                    _sessionLoadingPanel!.Start();
                }
                _panelHost = TopLevel.GetTopLevel(this) as ShellWindow
                    ?? throw new InvalidOperationException("AI workspace requires a mounted shell.");
                _panelHost.ShowSidePanel(CreateChatPanel());
                if (!_sessionInitialized)
                {
                    await _sessionPage!.RequestPresentationAsync("open", selection);
                    if (_stopping) return;
                    _sessionInitialized = true;
                    _sessionSelectionPending = false;
                    _sessionLoadingPanel!.Complete();
                }
                if (_stopping || version != _panelRequestVersion) return;
            }
            _logger.LogInformation("AI side panel changed open={Open}", open);
        }
        catch (Exception error)
        {
            if (_stopping || version != _panelRequestVersion) return;
            _sessionSelectionPending = false;
            _sessionLoadingPanel?.Fail();
            HidePanel();
            _status = "打开侧栏失败：" + error.Message;
            _logger.LogWarning(error, "Could not open AI side panel");
        }
        finally
        {
            if (_status is "正在打开侧栏…" or "正在关闭侧栏…") _status = null;
            PanelStateChanged?.Invoke();
        }
    }

    private void LoadPreferences()
    {
        if (_preferencesLoaded) return;
        _preferencesLoaded = true;
        try
        {
            if (File.Exists(PreferenceFile))
                _preferences = JsonSerializer.Deserialize<PanelPreferences>(File.ReadAllText(PreferenceFile), PreferenceJson) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _preferenceError = "侧栏偏好读取失败，本次使用场景默认值。";
            _logger.LogWarning(error, "Could not read AI side panel preferences");
        }
    }

    private void RememberPanelChoice(bool open)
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
        if (!_stopping && IsSidePanelOpen) await RequestSidePanelAsync(true);
    }

    public async Task RecreateWebViewAsync(CancellationToken token)
    {
        _sessionInitialized = false;
        await _dock.RecreateAsync(token);
        if (_sessionPage != null) await _sessionPage.RecreateBrowserAsync(token);
        if (!_stopping && IsSidePanelOpen) await RequestSidePanelAsync(true);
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
        var side = IsSidePanelOpen && _sessionPage is { } panel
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
        await _panelTask;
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
        HidePanel(release: true);
        await _panelTask;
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
