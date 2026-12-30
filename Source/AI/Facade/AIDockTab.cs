using Avalonia.Controls;

namespace HeronAI.Facade;

/// <summary>One native-dock tab body: a tab-only DSH page or a guest browser.</summary>
public sealed class AIDockTab : IDisposable
{
    private readonly AIDockWebPane? _web;
    private readonly Control? _browser;
    private bool _disposed;

    internal AIDockTab(string id, string title, string type, Control view, AIDockWebPane? web, Control? browser)
    {
        Id = id;
        Title = title;
        Type = type;
        View = view;
        _web = web;
        _browser = browser;
    }

    public string Id { get; }
    public string Title { get; }
    public string Type { get; }
    public Control View { get; }

    public static AIDockTab Native(string id, string title, string type, Control view) =>
        new(id, title, type, view, null, null);

    public void SetSurfaceVisible(bool visible)
    {
        if (_web != null) _web.SetSurfaceVisible(visible);
        if (_browser != null) _browser.IsVisible = visible;
    }

    public Task ReloadAsync(CancellationToken token = default) =>
        _web?.RecreateAsync(token) ?? Task.CompletedTask;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _web?.DisposeBrowser();
        if (_browser is IDisposable disposable) disposable.Dispose();
        if (_web == null && _browser == null && View is IDisposable native) native.Dispose();
    }
}
