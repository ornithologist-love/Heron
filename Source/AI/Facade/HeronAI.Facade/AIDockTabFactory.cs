using Avalonia.Controls;
using Microsoft.Web.WebView2.Core;

namespace HeronAI.Facade;

/// <summary>Creates native-dock tab bodies without owning the desktop chrome.</summary>
public sealed class AIDockTabFactory : IDisposable
{
    private readonly AIProductRuntime _runtime;
    private readonly TaskCompletionSource<CoreWebView2Environment>? _browserEnvironment;
    private bool _disposed;

    public AIDockTabFactory(AIProductRuntime runtime)
    {
        _runtime = runtime;
        if (OperatingSystem.IsWindows())
            _browserEnvironment = new TaskCompletionSource<CoreWebView2Environment>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public AIDockTab Create(AIDockOpenRequest request, string? sessionId, string id, string title, Action? close = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.Type == "browser" && OperatingSystem.IsWindows() && TryGuestUri(request.Url, out var guest) && guest != null)
        {
            var browser = CreateBrowserPane(guest, close);
            return new AIDockTab(id, title, request.Type, browser, null, browser);
        }

        var web = new AIDockWebPane(_runtime, BuildTabQuery(request, sessionId, id, title), close);
        return new AIDockTab(id, title, request.Type, web, web, null);
    }

    public static string ResolveId(AIDockOpenRequest request) =>
        request.Id ?? request.Type switch
        {
            "editor" when request.Path is { Length: > 0 } path => "editor:" + path,
            "browser" when request.Url is { Length: > 0 } url => "browser:" + url,
            _ => request.Type,
        };

    public static string ResolveTitle(AIDockOpenRequest request)
    {
        var title = request.Title ?? Path.GetFileName(request.Path ?? "") ?? request.Type;
        return string.IsNullOrWhiteSpace(title) ? request.Type : title;
    }

    public static bool TryGuestUri(string? value, out Uri? uri)
    {
        uri = null;
        return value is { Length: > 0 and <= 16384 } && Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static string BuildTabQuery(AIDockOpenRequest request, string? sessionId, string id, string title)
    {
        var parts = new List<string>
        {
            "tabType=" + Uri.EscapeDataString(request.Type),
            "tabId=" + Uri.EscapeDataString(id),
            "title=" + Uri.EscapeDataString(title),
        };
        if (!string.IsNullOrEmpty(sessionId)) parts.Add("sessionId=" + Uri.EscapeDataString(sessionId));
        if (!string.IsNullOrEmpty(request.Path)) parts.Add("path=" + Uri.EscapeDataString(request.Path));
        if (!string.IsNullOrEmpty(request.Url)) parts.Add("url=" + Uri.EscapeDataString(request.Url));
        if (request.Line is > 0) parts.Add("line=" + request.Line.Value);
        return string.Join("&", parts);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private Control CreateBrowserPane(Uri uri, Action? close)
    {
        EnsureBrowserEnvironment();
        var tab = new AINativeBrowserTab(
            () => _browserEnvironment!.Task,
            TryGuestUri,
            (_, _, _, _, _, _) => { },
            close ?? (() => { }));
        tab.Navigate(uri);
        return tab;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async void EnsureBrowserEnvironment()
    {
        if (_browserEnvironment!.Task.IsCompleted) return;
        try
        {
            var profile = Path.TrimEndingDirectorySeparator(_runtime.WebViewProfileDirectory) + "-ade-browser";
            Directory.CreateDirectory(profile);
            _browserEnvironment.TrySetResult(await CoreWebView2Environment.CreateAsync(userDataFolder: profile));
        }
        catch (Exception error) { _browserEnvironment.TrySetException(error); }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
