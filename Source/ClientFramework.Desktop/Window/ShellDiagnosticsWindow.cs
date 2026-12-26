using Avalonia.Controls;
using Avalonia.Media;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Non-modal secondary window hosting a plugin's <see cref="IClientDiagnosticsWindow" /> panel
///     inside a self-drawn title bar matching <see cref="ShellWindow" />.
/// </summary>
public sealed class ShellDiagnosticsWindow : ShellToolWindow
{
    private readonly IClientDiagnosticsWindow _source;
    private readonly IClientDiagnosticsPanel _panel;
    private Task? _release;

    public ShellDiagnosticsWindow(
        IClientDiagnosticsWindow source,
        Window owner,
        IImage? titleIcon = null,
        Func<bool>? isExiting = null) : base(isExiting ?? (static () => false))
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(owner);
        _source = source;
        _panel = source.OpenPanel();

        Title = source.Title;
        Width = 1180;
        Height = 780;
        MinWidth = 760;
        MinHeight = 520;
        if (owner.Icon != null) Icon = owner.Icon;
        if (titleIcon != null) TitleIcon = titleIcon;
        Background = owner.Background;
        Body = _panel.View;
        Opened += (_, _) => Serilog.Log.ForContext("SourceContext", "Window").Information("Diagnostics window opened title={Title}", source.Title);
    }

    public IClientDiagnosticsWindow Source => _source;

    public void HideForBackground() => Hide();

    public void Reshow(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!IsVisible) Show(owner);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public Task ReleaseAsync()
    {
        if (_release != null) return _release;
        var panel = _panel;
        ReleaseContent();
        return _release = ReleaseCoreAsync(panel);
    }

    private async Task ReleaseCoreAsync(IClientDiagnosticsPanel panel)
    {
        try { await _source.ClosePanelAsync(panel, CancellationToken.None); }
        catch (Exception error)
        {
            Serilog.Log.ForContext("SourceContext", "Window").Warning(error, "Diagnostics panel release failed");
        }
    }
}
