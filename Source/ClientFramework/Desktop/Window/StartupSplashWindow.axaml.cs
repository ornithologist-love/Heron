using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Heron.ClientFramework.Runtime;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Borderless sharp-cornered startup splash window that surfaces live
///     initialization stages in a compact bottom bar while recording per-plugin timings for logs.
/// </summary>
public sealed partial class StartupSplashWindow : Window, IStartupProgress
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _elapsedTimer;
    private readonly List<StartupTimingEntry> _timings = [];
    private double _currentProgress;
#if DEBUG
    private Action? _applyBrand;
    private string? _lastStatus;

    private void InitializeComponentState()
    {
        Icon = ShellBranding.WindowIcon;
        BrandIconImage.Source = ShellBranding.TitleIcon;
        _applyBrand?.Invoke();
        if (_lastStatus != null) Report(_lastStatus, _currentProgress);
    }
#endif

    public StartupSplashWindow()
    {
        InitializeComponent();
        Icon = ShellBranding.WindowIcon;
        BrandIconImage.Source = ShellBranding.TitleIcon;
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _elapsedTimer.Tick += (_, _) => UpdateElapsed();
        Opened += (_, _) => _elapsedTimer.Start();
        Closed += (_, _) => _elapsedTimer.Stop();
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };
    }

    public StartupSplashWindow(
        string productTitle,
        string? subtitle = null,
        string? version = null,
        string? editionBadge = null,
        IImage? brandIcon = null)
        : this()
    {
#if DEBUG
        _applyBrand = Apply;
#endif
        Apply();
        void Apply() => ApplyBrand(productTitle, subtitle, version, editionBadge, brandIcon);
    }

    private void ApplyBrand(string productTitle, string? subtitle, string? version, string? editionBadge, IImage? brandIcon)
    {
        Title = productTitle;
        ProductTitleText.Text = productTitle;
        ProductSubtitleText.Text = subtitle ?? string.Empty;
        ProductSubtitleText.IsVisible = !string.IsNullOrWhiteSpace(subtitle);
        VersionText.Text = version ?? string.Empty;
        VersionText.IsVisible = !string.IsNullOrWhiteSpace(version);
        if (!string.IsNullOrWhiteSpace(editionBadge))
        {
            EditionBadgeText.Text = editionBadge;
            EditionBadge.IsVisible = true;
        }
        if (brandIcon != null) BrandIconImage.Source = brandIcon;
    }

    public long ElapsedMilliseconds => _clock.ElapsedMilliseconds;
    public IReadOnlyList<StartupTimingEntry> Timings => _timings;

    public StartupTimingReport BuildReport() => new(_clock.ElapsedMilliseconds, _timings.ToArray());

    public void Report(string status, double progress, string? detail = null)
    {
        var clamped = Math.Clamp(progress, 0d, 1d);
        void Apply()
        {
            _currentProgress = Math.Max(_currentProgress, clamped);
            StatusText.Text = string.IsNullOrWhiteSpace(detail) ? status : $"{status} ({detail})";
#if DEBUG
            _lastStatus = StatusText.Text;
#endif
            StartupProgressBar.Value = _currentProgress * 100d;
            PercentText.Text = $"{(int)Math.Round(_currentProgress * 100d)}%";
            if (_currentProgress >= 1d) _elapsedTimer.Stop();
            UpdateElapsed();
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply, DispatcherPriority.Render);
    }

    public void RecordTiming(StartupTimingEntry entry)
    {
        if (Dispatcher.UIThread.CheckAccess()) _timings.Add(entry);
        else Dispatcher.UIThread.Post(() => _timings.Add(entry), DispatcherPriority.Background);
    }

    private void UpdateElapsed() => ElapsedText.Text = $"{_clock.Elapsed.TotalSeconds:0.0}s";
}
