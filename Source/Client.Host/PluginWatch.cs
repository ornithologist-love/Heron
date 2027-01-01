#if DEBUG
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Heron.ClientControls;

namespace Heron.ClientHost;

internal sealed partial class HostModel
{
    private readonly List<WeakReference<object>> _cachedViews = [];

    private async Task StartPluginWatchAsync()
    {
        if (Environment.GetEnvironmentVariable("HeronPluginL2") != "true" ||
            Environment.GetEnvironmentVariable("HeronWatchPlugin") != "true" || !Program.Watching ||
            Program.WatchDirectory == null || Program.Options.PluginDirectories is not [var source]) return;
        // This host stages one plugin. Never capture its page factories in the long-lived watcher.
        await _core.WatchDevelopmentBuildsAsync([source], _ => CapturePages());
    }

    private Action CapturePages()
    {
        var pageID = SelectedNavigationItem?.PageKey;
        var state = new Dictionary<string, string>();
        if (pageID != AutomationPageKey && PageContent is IDevelopmentViewState active) active.Capture(state);
        return () =>
        {
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: HostWindow shell })
                throw new InvalidOperationException("Plugin requires the desktop shell.");
            foreach (var reference in _cachedViews.ToArray())
                if (reference.TryGetTarget(out var view)) shell.RemoveCachedPage(view);
            _cachedViews.Clear();
            foreach (var old in _pages.Values)
            {
                MountedPages.Remove(old);
                old.Dispose();
            }
            _pages.Clear();
            Refresh();
            if (pageID == null || pageID == AutomationPageKey ||
                NavigationItems.FirstOrDefault(n => n.PageKey == pageID) is not { } item) return;
            if (SelectedNavigationItem == item) OnSelectedNavigationItemChanged(item);
            else SelectedNavigationItem = item;
            (PageContent as IDevelopmentViewState)?.Restore(state);
        };
    }
}
#endif
