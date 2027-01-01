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
        return ReleaseView(view, fromCache);
    }

#if DEBUG
    internal bool TryReleaseForDevelopment(ClientPluginPage source) =>
        ReferenceEquals(page, source) && !KeepMounted && page.TryReleaseView != null &&
        (_view == null || ReleaseView(_view, false));
#endif

    private bool ReleaseView(Control view, bool fromCache)
    {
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
#if DEBUG
    internal bool SupportsRefresh => !KeepMounted && _view != null &&
        (page.RecreateView != null || CanRecreate(_view));

    private bool CanRecreate(Control view) =>
        page.TryReleaseView == null && NativePageDeck.GetReleaseGuard(view) != null;

    // The page factory owns bindings and the model. Do not release or reinitialize the plugin's services.
    internal Control? RefreshView(Control old)
    {
        if (!ReferenceEquals(old, _view) || !SupportsRefresh) return old;
        Control? next;
        if (page.RecreateView != null)
            next = page.RecreateView(old);
        else
        {
            if (!NativePageDeck.CanReleaseCachedView(old)) return null;
            next = page.CreateView();
        }
        if (next == null || ReferenceEquals(old, next)) return next;
        if (next.Parent != null) throw new InvalidOperationException($"Page '{Id}' returned an attached view.");
        next.IsVisible = old.IsVisible;
        _activity = NativePageActivity.Transfer(_activity, next, () =>
        {
            // Unsubscribe the old view first, then let the new one claim any single-owner model callbacks.
            var model = next.DataContext;
            if (model != null && ReferenceEquals(old.DataContext, model)) next.DataContext = null;
            old.DataContext = null;
            if (model != null && next.DataContext == null) next.DataContext = model;
        });
        _view = next;
        return next;
    }
#endif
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
