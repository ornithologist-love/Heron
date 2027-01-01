using Avalonia.Controls;
using Avalonia.Media;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Non-modal secondary window hosting a plugin's <see cref="IClientDiagnosticsWindow" /> panel
///     inside a self-drawn 40px title bar matching <see cref="ShellWindow" />.
/// </summary>
public sealed class ShellDiagnosticsWindow : Window
{
    private readonly IClientDiagnosticsWindow _source;
    private readonly IClientDiagnosticsPanel _panel;
    private readonly Func<bool> _isExiting;
    private Task? _release;
    private bool _closingForExit;

    public ShellDiagnosticsWindow(
        IClientDiagnosticsWindow source,
        Window owner,
        IImage? titleIcon = null,
        Func<bool>? isExiting = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(owner);
        _source = source;
        _isExiting = isExiting ?? (static () => false);
        _panel = source.OpenPanel();

        Title = source.Title;
        Width = 1180;
        Height = 780;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Icon = owner.Icon ?? ShellBranding.WindowIcon;
        Background = owner.Background;
        ExtendClientAreaToDecorationsHint = true;
        WindowDecorations = WindowDecorations.Full;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorationsTheme = ShellWindow.CreateDecorationsTheme();

        Content = ShellWindow.CreateSecondaryLayout(this, source.Title,
            new ContentControl { Content = _panel.View }, titleIcon ?? ShellBranding.TitleIcon);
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

    public void CloseForExit()
    {
        _closingForExit = true;
        Close();
    }

    public Task ReleaseAsync()
    {
        if (_release != null) return _release;
        var panel = _panel;
        Content = null;
        return _release = ReleaseCoreAsync(panel);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closingForExit && !_isExiting())
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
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
