using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Heron.ClientFramework.Shell;

public partial class ShellWindow
{
    public override void Hide()
    {
        var stateBeforeHide = OperatingSystem.IsWindows() && IsVisible ? WindowState : (WindowState?)null;
        base.Hide();

        // Avalonia 12.1.3 shows hidden Win32 windows using its cached state. Native maximize
        // and restore update the visible state but can leave that cache stale.
        if (stateBeforeHide is WindowState.Normal or WindowState.Maximized)
            WindowState = stateBeforeHide.Value;
    }

    /// <summary>Opt into delayed suspension while hidden in the Windows tray.</summary>
    protected void EnableTraySleep(TimeSpan delay, Func<bool> exiting, Action<bool> setSleeping,
        Action<int>? trimFailed = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        var timer = new DispatcherTimer { Interval = delay };
        var sleeping = false;
        PropertyChanged += VisibilityChanged;
        timer.Tick += Suspend;
        Closed += (_, _) =>
        {
            timer.Stop();
            timer.Tick -= Suspend;
            PropertyChanged -= VisibilityChanged;
        };

        void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property != IsVisibleProperty) return;
            timer.Stop();
            if (IsVisible && sleeping)
            {
                sleeping = false;
                setSleeping(false);
            }
            else if (!IsVisible && !exiting()) timer.Start();
        }

        void Suspend(object? sender, EventArgs args)
        {
            timer.Stop();
            if (IsVisible || exiting()) return;
            sleeping = true;
            setSleeping(true);
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
                desktop.Windows.Any(window => window.IsVisible)) return;

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            using var process = Process.GetCurrentProcess();
            if (!EmptyWorkingSet(process.Handle)) trimFailed?.Invoke(Marshal.GetLastWin32Error());
        }
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);
}
