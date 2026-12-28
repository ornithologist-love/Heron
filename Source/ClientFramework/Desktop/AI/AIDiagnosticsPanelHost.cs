using Avalonia.Controls;
using Heron.ClientFramework.Abstractions;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

public sealed class AIDiagnosticsPanelHost : IClientDiagnosticsWindow, IAsyncDisposable
{
    private readonly AIDiagnosticsController _controller;

    public AIDiagnosticsPanelHost(
        AIProductRuntime runtime,
        Func<CancellationToken, Task> reloadViews,
        Func<CancellationToken, Task>? recreateViews = null,
        Func<CancellationToken, Task<string>>? captureInputDiagnostics = null) =>
        _controller = new AIDiagnosticsController(runtime, reloadViews, recreateViews, captureInputDiagnostics);

    public string Title => _controller.Title;

    public IClientDiagnosticsPanel OpenPanel() => new HostedPanel(_controller.CreatePanel());

    public ValueTask ClosePanelAsync(IClientDiagnosticsPanel panel, CancellationToken cancellationToken)
    {
        if (panel is HostedPanel hosted) _controller.ReleasePanel(hosted.Panel);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _controller.DisposeAsync();

    private sealed class HostedPanel(AIDiagnosticsPanel panel) : IClientDiagnosticsPanel
    {
        public AIDiagnosticsPanel Panel => panel;
        public Control View => panel;
    }
}
