using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Heron.ClientFramework.Infrastructure;
using HeronAI.Facade;
using Microsoft.Extensions.Logging;

namespace Heron.ClientFramework.AI;

/// <summary>Hosts a fixed session while another pane owns the main workspace view.</summary>
internal sealed class DockConversationView : Grid, IDisposable
{
    private readonly string _sessionID;
    private readonly ILogger _logger;
    private bool _visible;
    private bool _selected;
    private bool _disposed;
    private int _generation;

    public DockConversationView(AIRuntime runtime, string sessionID, ILogger logger)
    {
        _sessionID = sessionID;
        _logger = logger;
        Page = new AIView(runtime, "dock", manageBrowserVisibility: false);
        Page.PresentationReady += SelectSession;
        Page.LoadStateChanged += OnLoadStateChanged;
        Page.DockSessionChanged += OnSessionChanged;
        Children.Add(Page);
        DetachedFromVisualTree += (_, _) => ResetSelection();
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, UpdateSurface);
#endif
        AttachedToVisualTree += (_, _) =>
        {
            // AIView navigates on first attach only. Reparenting can destroy its native adapter.
            if (_generation == 0) return;
            var generation = _generation;
            Dispatcher.UIThread.Post(async () =>
            {
                if (_disposed || generation != _generation || VisualRoot == null) return;
                if (Page.IsReady) SelectSession();
                else
                {
                    try { await Page.ReloadRuntimeAsync(); }
                    catch (Exception error) { _logger.LogWarning(error, "Moved conversation could not reload"); }
                }
            }, DispatcherPriority.Loaded);
        };
    }

    public AIView Page { get; }
    public event Action<string>? SessionRequested;

    public void SetSurfaceVisible(bool visible)
    {
        _visible = visible;
        UpdateSurface();
    }

    private void UpdateSurface() => NativeWebViewPageVisibility.SetContentReady(Page.Browser,
        !_disposed && _visible && _selected && Page.IsReady && Page.DockSessionID == _sessionID);

    private void OnLoadStateChanged()
    {
        if (!Page.IsReady) ResetSelection();
    }

    private void ResetSelection()
    {
        _generation++;
        _selected = false;
        UpdateSurface();
    }

    private async void SelectSession()
    {
        if (_disposed || !Page.IsReady || VisualRoot == null) return;
        ResetSelection();
        var generation = _generation;
        try
        {
            var result = await Page.RequestPresentationAsync("dock-select", _sessionID);
            if (generation != _generation) return;
            _selected = result.ValueKind == JsonValueKind.True;
            UpdateSurface();
        }
        catch (Exception error)
        {
            if (generation == _generation) _logger.LogWarning(error, "Dock session selection failed");
        }
    }

    private void OnSessionChanged(string? id)
    {
        if (!_selected || !Page.IsReady) return;
        UpdateSurface();
        if (string.IsNullOrWhiteSpace(id) || id == _sessionID) return;
        SelectSession();
        SessionRequested?.Invoke(id);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetSelection();
        Page.PresentationReady -= SelectSession;
        Page.LoadStateChanged -= OnLoadStateChanged;
        Page.DockSessionChanged -= OnSessionChanged;
        Page.Dispose();
    }
}
