using System;
using Avalonia.Controls;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Runtime;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Heron.ClientFramework.Shell;

public sealed partial class PluginPageViewModel(ClientPluginPage page) : ViewModelBase, IDisposable
{
    public string Id => page.Id;
    public bool KeepMounted => page.KeepMounted;
    internal event Action<PluginPageViewModel>? ViewReleased;
    private Control? _view;
    private IDisposable? _activity;
    internal bool HasReleasePolicy => !KeepMounted && _view != null &&
        (page.TryReleaseView != null || NativePageDeck.GetReleaseGuard(_view) != null);
    internal bool CanCacheRelease => !KeepMounted && page.TryReleaseView == null && _view != null &&
        NativePageDeck.CanReleaseCachedView(_view);
    internal bool ReleasesOnDeactivation => page.TryReleaseView != null;
    public Control View
    {
        get
        {
            if (_view is not null) return _view;
            _view = page.CreateView();
            _activity = NativePageActivity.Bind(_view);
            Serilog.Log.ForContext<PluginPageViewModel>().Information(
                "Plugin page {PageId} created view={ViewType}", Id, _view.GetType().FullName);
            return _view;
        }
    }
    // Legacy plugin callbacks still release eagerly. An explicitly rebuildable native view can instead
    // be kept warm by the deck. Unknown factories may return a singleton and must not be reset by the host.
    internal bool TryReleaseInactiveView(bool fromCache = false)
    {
        if (KeepMounted || IsActive || _view is not { } view) return false;
        if (page.TryReleaseView is { } release)
        {
            if (!release(view)) return false;
        }
        else if (!fromCache || !NativePageDeck.CanReleaseCachedView(view)) return false;
        _activity?.Dispose();
        _activity = null;
        _view = null;
        ViewReleased?.Invoke(this);
        if (page.TryReleaseView == null) view.ClearValue(Control.DataContextProperty);
        return true;
    }
    public void Dispose()
    {
        TryReleaseInactiveView();
        _activity?.Dispose();
        _activity = null;
        if (_view != null && NativePageDeck.GetReleaseGuard(_view) != null)
            _view.ClearValue(Control.DataContextProperty);
        _view = null;
    }
    public Control CreateView() => View;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostMaxWidth), nameof(HostMaxHeight), nameof(HostOpacity), nameof(HostZIndex))]
    private bool _isActive;
    partial void OnIsActiveChanged(bool value)
    {
        if (!value) TryReleaseInactiveView();
    }
    public double HostMaxWidth => IsActive ? double.PositiveInfinity : 1;
    public double HostMaxHeight => IsActive ? double.PositiveInfinity : 50;
    public double HostOpacity => IsActive ? 1 : 0;
    public int HostZIndex => IsActive ? 1 : 0;
}
