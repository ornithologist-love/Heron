using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

public sealed partial class AIView
{
    private readonly Grid _browserSurface = new();
    private readonly Canvas _nativeBrowserLayer = new() { IsHitTestVisible = false };
    private readonly Dictionary<string, NativeBrowserSeat> _nativeBrowserTabs = new(StringComparer.Ordinal);
    private Uri? _nativeBrowserOrigin;
    private string? _nativeBrowserScriptId;
    private Task<CoreWebView2Environment>? _nativeBrowserEnvironment;

    [SupportedOSPlatform("windows")]
    private async Task PrepareNativeBrowserBridgeAsync(CoreWebView2 browser, Uri uri)
    {
        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (_nativeBrowserOrigin?.AbsoluteUri == origin + "/" && _nativeBrowserScriptId != null) return;
        if (_nativeBrowserScriptId != null) browser.RemoveScriptToExecuteOnDocumentCreated(_nativeBrowserScriptId);
        using var stream = typeof(AIView).Assembly.GetManifestResourceStream("HeronAI.NativeBrowserBridge.js")!;
        using var reader = new StreamReader(stream);
        var script = reader.ReadToEnd();
        _nativeBrowserScriptId = await browser.AddScriptToExecuteOnDocumentCreatedAsync(script.TrimEnd() +
            $"({JsonSerializer.Serialize(origin)}, {JsonSerializer.Serialize(_runtime.PickArchivedSession != null)});");
        _nativeBrowserOrigin = new Uri(origin);
    }

    [SupportedOSPlatform("windows")]
    private void OnNativeBrowserMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || _ownerWindow == null || _nativeBrowserOrigin == null ||
            _windowsBrowser is not { } browser || !SameOrigin(args.Source, _nativeBrowserOrigin) ||
            !SameOrigin(browser.Source, _nativeBrowserOrigin)) return;

        try
        {
            var body = args.WebMessageAsJson;
            if (body.Length > 36 * 1024) return;
            using var message = JsonDocument.Parse(body);
            var root = message.RootElement;
            if (root.ValueKind == JsonValueKind.Object && ReadString(root, "event") == "heron-ai-pick-icon" &&
                ReadString(root, "requestId") is { Length: > 0 and <= 128 } iconRequest)
            {
                _ = PickIconAsync(browser, _ownerWindow, _nativeBrowserOrigin, iconRequest, root.Clone());
                return;
            }
            if (body.Length > 32768) return;
            if (_view == "dock" && root.ValueKind == JsonValueKind.Object && ReadString(root, "event") == "heron-ai-dock-close")
            {
                PublishCloseTab(browser, null);
                return;
            }
            if (root.ValueKind == JsonValueKind.Object && ReadString(root, "event") == "heron-ai-pick-archive" &&
                ReadString(root, "requestId") is { Length: > 0 and <= 128 } archiveRequest)
            {
                _ = PickArchivedSessionAsync(browser, _ownerWindow, _nativeBrowserOrigin, archiveRequest);
                return;
            }
            if (root.ValueKind == JsonValueKind.Object && ReadString(root, "event") == "heron-ai-pick-workspace" &&
                ReadString(root, "requestId") is { Length: > 0 and <= 128 } requestId)
            {
                _ = PickWorkspaceAsync(browser, _ownerWindow, _nativeBrowserOrigin, requestId);
                return;
            }
            if (root.ValueKind != JsonValueKind.Object || ReadString(root, "event") != "dsh-native-browser-command" ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != 1 ||
                ReadString(root, "tabId") is not { Length: > 0 and <= 256 } tabId) return;
            HandleNativeBrowserCommand(tabId, ReadString(root, "action"), root);
        }
        catch (Exception error) when (error is JsonException or COMException or InvalidOperationException)
        {
            _runtime.Logger.LogDebug("ADE browser message rejected ErrorType={ErrorType}", error.GetType().Name);
        }
    }

    public Func<Window, JsonElement, Task<JsonElement?>>? PickSidebarIcon { get; set; }

    [SupportedOSPlatform("windows")]
    private async Task PickIconAsync(CoreWebView2 browser, Window owner, Uri origin, string requestId, JsonElement request)
    {
        var pick = PickSidebarIcon;
        JsonElement? result = null;
        var failed = false;
        try
        {
            if (pick != null) result = await pick(owner, request);
        }
        catch (Exception e)
        {
            failed = true;
            _runtime.Logger.LogWarning("Icon picker failed ErrorType={Type}", e.GetType().Name);
        }
        try
        {
            if (_disposed || browser != _windowsBrowser || !SameOrigin(browser.Source, origin)) return;
            browser.PostWebMessageAsJson(JsonSerializer.Serialize(new
                { @event = "heron-ai-icon-picked", requestId, supported = pick != null, failed, result }, WebJson));
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
    }

    private bool _pickingWorkspace;
    private bool _pickingArchive;

    [SupportedOSPlatform("windows")]
    private async Task PickArchivedSessionAsync(CoreWebView2 browser, Window owner, Uri origin, string requestId)
    {
        string? fileName = null, markdown = null, error = null;
        if (_pickingArchive) error = "会话选择器已打开。";
        else if (_runtime.PickArchivedSession is not { } pick) error = "当前客户端不支持附加历史会话。";
        else if (!_runtime.CanPickArchivedSession)
            error = "当前「会话归档」插件未提供历史会话选择功能。请在「设置 → 插件市场」安装或更新该插件，然后重启客户端。";
        else
        {
            _pickingArchive = true;
            try
            {
                if (await pick(owner) is { } file)
                {
                    if (System.Text.Encoding.UTF8.GetByteCount(file.Markdown) > 512 * 1024)
                        error = "此会话的 Markdown 超过 512 KiB，无法附加。请选择较短的会话。";
                    else (fileName, markdown) = file;
                }
            }
            catch (Exception exception)
            {
                error = "无法打开历史会话选择器，请重试。";
                _runtime.Logger.LogWarning("Archive picker failed ErrorType={Type}", exception.GetType().Name);
            }
            finally { _pickingArchive = false; }
        }
        try
        {
            if (_disposed || browser != _windowsBrowser || !SameOrigin(browser.Source, origin)) return;
            browser.PostWebMessageAsJson(JsonSerializer.Serialize(new
                { @event = "heron-ai-archive-picked", requestId, fileName, markdown, error }, WebJson));
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
    }

    [SupportedOSPlatform("windows")]
    private async Task PickWorkspaceAsync(CoreWebView2 browser, Window owner, Uri origin, string id)
    {
        if (_pickingWorkspace) return;
        _pickingWorkspace = true;
        string? path = null, error = null;
        try
        {
            // Only a path from the OS dialog is admitted. No path is accepted from page messages.
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = "选择工作区", AllowMultiple = false });
            using var folder = folders.FirstOrDefault();
            if (folder != null)
            {
                path = folder.TryGetLocalPath() ?? throw new InvalidOperationException();
                if (_disposed || browser != _windowsBrowser || !SameOrigin(browser.Source, origin)) return;
                await _runtime.RegisterPickedWorkspaceAsync(path);
            }
        }
        catch (Exception exception)
        {
            path = null;
            error = "无法添加该工作区，请选择独立的本地工程目录。";
            _runtime.Logger.LogDebug("Workspace picker failed ErrorType={Type}", exception.GetType().Name);
        }
        finally { _pickingWorkspace = false; }
        try
        {
            if (_disposed || browser != _windowsBrowser || !SameOrigin(browser.Source, origin)) return;
            var args = JsonSerializer.Serialize(new[] { id, path, error });
            await browser.ExecuteScriptAsync($"if (location.origin === {JsonSerializer.Serialize(origin.GetLeftPart(UriPartial.Authority))}) globalThis.heronWorkspacePicked?.(...{args})");
        }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
    }

    [SupportedOSPlatform("windows")]
    private void HandleNativeBrowserCommand(string tabId, string? action, JsonElement root)
    {
        if (action == "dispose")
        {
            if (_nativeBrowserTabs.Remove(tabId, out var removed) && removed.Tab is { } old)
            {
                old.Dispose();
                _nativeBrowserLayer.Children.Remove(old);
            }
            return;
        }
        var seat = _nativeBrowserTabs.GetValueOrDefault(tabId);
        switch (action)
        {
            case "layout":
                if (!root.TryGetProperty("visible", out var visible) ||
                    visible.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
                if (visible.ValueKind == JsonValueKind.False)
                {
                    if (seat == null) return;
                    seat.Bounds = null;
                }
                else
                {
                    if (!root.TryGetProperty("bounds", out var value) || !NativeBrowserBounds.TryRead(value, out var bounds)) return;
                    seat ??= AddNativeBrowserSeat(tabId);
                    seat.Bounds = bounds;
                }
                PlaceNativeBrowser(seat);
                break;
            case "navigate":
                if (!TryGetGuestUri(ReadString(root, "url"), out var uri))
                {
                    PublishNativeBrowserState(tabId, "", "", false, false, false, new(-1, "Navigation blocked"));
                    return;
                }
                seat ??= AddNativeBrowserSeat(tabId);
                if (seat.Tab == null)
                {
                    seat.Tab = new AINativeBrowserTab(GetNativeBrowserEnvironmentAsync, TryGetGuestUri,
                        (url, title, loading, back, forward, error) => PublishNativeBrowserState(tabId, url, title, loading, back, forward, error),
                        () => PublishCloseTab(_windowsBrowser, tabId));
                    _nativeBrowserLayer.Children.Add(seat.Tab);
                }
                seat.Tab.Navigate(uri!);
                PlaceNativeBrowser(seat);
                break;
            case "goBack":
            case "goForward":
            case "reload":
            case "stop":
                seat?.Tab?.Command(action);
                break;
        }
    }

    private NativeBrowserSeat AddNativeBrowserSeat(string tabId)
    {
        var seat = new NativeBrowserSeat();
        _nativeBrowserTabs.Add(tabId, seat);
        return seat;
    }

    [SupportedOSPlatform("windows")]
    private Task<CoreWebView2Environment> GetNativeBrowserEnvironmentAsync()
    {
        if (_nativeBrowserEnvironment is not { IsFaulted: false, IsCanceled: false })
        {
            var profile = Path.TrimEndingDirectorySeparator(_runtime.WebViewProfileDirectory) + "-ade-browser";
            _nativeBrowserEnvironment = CoreWebView2Environment.CreateAsync(userDataFolder: profile);
        }
        return _nativeBrowserEnvironment;
    }

    private bool TryGetGuestUri(string? value, out Uri? uri)
    {
        uri = null;
        return value is { Length: > 0 and <= 16384 } && Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) &&
            (_nativeBrowserOrigin == null || !(uri.Port == _nativeBrowserOrigin.Port &&
                (uri.IsLoopback && _nativeBrowserOrigin.IsLoopback || SameOrigin(value, _nativeBrowserOrigin))));
    }

    private static bool SameOrigin(string value, Uri origin) =>
        Uri.TryCreate(value, UriKind.Absolute, out var source) && source.Scheme == origin.Scheme &&
        source.Port == origin.Port && source.IdnHost == origin.IdnHost;

    [SupportedOSPlatform("windows")]
    private void PublishCloseTab(CoreWebView2? browser, string? guestId)
    {
        if (_disposed || browser == null || browser != _windowsBrowser || _nativeBrowserOrigin == null ||
            _ownerWindow is not { IsActive: true } || !_browser.IsEffectivelyVisible) return;
        try
        {
            if (!SameOrigin(browser.Source, _nativeBrowserOrigin)) return;
            if (guestId == null && DockCloseRequested is { } closeDockTab)
            {
                closeDockTab();
                return;
            }
            browser.PostWebMessageAsJson(JsonSerializer.Serialize(new
                { @event = "heron-ai-close-tab", version = 1, guestId }, WebJson));
            if (guestId != null) _windowsController?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    [SupportedOSPlatform("windows")]
    private void PublishNativeBrowserState(string tabId, string url, string title, bool loading, bool canGoBack, bool canGoForward,
        AINativeBrowserTab.LoadError? error)
    {
        if (_disposed || _nativeBrowserOrigin == null ||
            _windowsBrowser is not { } browser || !SameOrigin(browser.Source, _nativeBrowserOrigin)) return;
        try
        {
            browser.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                @event = "dsh-native-browser-state", version = 1, tabId, url, title, loading, canGoBack, canGoForward, error,
            }, WebJson));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void OnNativeBrowserScalingChanged(object? sender, EventArgs args) => UpdateNativeBrowserLayout();

    private void OnNativeBrowserWindowMoved(object? sender, PixelPointEventArgs args)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var seat in _nativeBrowserTabs.Values) seat.Tab?.NotifyWindowPosition();
    }

    private void UpdateNativeBrowserLayout()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var seat in _nativeBrowserTabs.Values) PlaceNativeBrowser(seat);
    }

    [SupportedOSPlatform("windows")]
    private void PlaceNativeBrowser(NativeBrowserSeat seat)
    {
        if (seat.Tab == null) return;
        // Window deactivation doesn't hide the window or its native child surfaces.
        if (seat.Bounds is not { } bounds || _ownerWindow is not { IsVisible: true } owner ||
            owner.WindowState == WindowState.Minimized || !_browser.IsEffectivelyVisible)
        {
            seat.Tab.Place(null);
            return;
        }
        // CSS pixels include the main WebView's page zoom. Avalonia measures in DIPs.
        var scale = bounds.Dpr / owner.RenderScaling;
        var rectangle = new Rect(bounds.X * scale, bounds.Y * scale, bounds.Width * scale, bounds.Height * scale);
        var clipped = rectangle.Intersect(new Rect(_nativeBrowserLayer.Bounds.Size));
        seat.Tab.Place(clipped.Width > 0 && clipped.Height > 0 ? clipped : null);
    }

    private void ClearNativeBrowserTabs()
    {
        if (OperatingSystem.IsWindows())
            foreach (var seat in _nativeBrowserTabs.Values) seat.Tab?.Dispose();
        _nativeBrowserLayer.Children.Clear();
        _nativeBrowserTabs.Clear();
    }

    private static string? ReadString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private sealed class NativeBrowserSeat
    {
        internal AINativeBrowserTab? Tab { get; set; }
        internal NativeBrowserBounds? Bounds { get; set; }
    }

    private readonly record struct NativeBrowserBounds(double X, double Y, double Width, double Height, double Dpr)
    {
        internal static bool TryRead(JsonElement value, out NativeBrowserBounds bounds)
        {
            bounds = default;
            if (value.ValueKind != JsonValueKind.Object ||
                !TryGetNumber(value, "x", out var x) || !TryGetNumber(value, "y", out var y) ||
                !TryGetNumber(value, "width", out var width) || !TryGetNumber(value, "height", out var height) ||
                !TryGetNumber(value, "dpr", out var dpr) || width <= 0 || height <= 0 || dpr is <= 0 or > 64) return false;
            bounds = new(x, y, width, height, dpr);
            return true;
        }

        private static bool TryGetNumber(JsonElement value, string key, out double number)
        {
            number = 0;
            return value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.Number &&
                property.TryGetDouble(out number) && Math.Abs(number) <= 1_000_000;
        }
    }
}
