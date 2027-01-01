using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Keeps a bounded working set of rebuildable native views; pinned views do not consume the cache budget.
///     The selected page is never evicted. KeepMounted plugins are hosted separately by PluginPageHost.
/// </summary>
public sealed partial class NativePageDeck : Grid
{
    public static readonly StyledProperty<object?> ActivePageProperty =
        AvaloniaProperty.Register<NativePageDeck, object?>(nameof(ActivePage));

    public static readonly StyledProperty<int> CacheCapacityProperty =
        AvaloniaProperty.Register<NativePageDeck, int>(nameof(CacheCapacity), 3, validate: value => value >= 0);
    public static readonly StyledProperty<TimeSpan> IdleTimeoutProperty =
        AvaloniaProperty.Register<NativePageDeck, TimeSpan>(nameof(IdleTimeout), TimeSpan.FromMinutes(10),
            validate: value => value >= TimeSpan.Zero);
    public static readonly AttachedProperty<Func<bool>?> ReleaseGuardProperty =
        AvaloniaProperty.RegisterAttached<NativePageDeck, Control, Func<bool>?>("ReleaseGuard");

    private sealed class Entry(Control view)
    {
        public Control View { get; } = view;
        public long Visit { get; set; }
        public long? HiddenSince { get; set; }
    }

    private readonly Dictionary<object, Entry> _views = new(ReferenceEqualityComparer.Instance);
    private readonly DispatcherTimer _sweepTimer = new();
    private readonly TimeProvider _time;
    private object? _emptyWorkspaceKey;
    private long _visit;
    private bool _attached, _trimQueued;
    internal bool LastActivationWasWarm { get; private set; }

    public NativePageDeck() : this(TimeProvider.System) { }

    internal NativePageDeck(TimeProvider time)
    {
        _time = time;
        _sweepTimer.Tick += (_, _) => TrimCache();
    }

    static NativePageDeck()
    {
        ActivePageProperty.Changed.AddClassHandler<NativePageDeck>((deck, _) => deck.SyncActivePage());
        CacheCapacityProperty.Changed.AddClassHandler<NativePageDeck>((deck, _) => deck.QueueTrim());
        IdleTimeoutProperty.Changed.AddClassHandler<NativePageDeck>((deck, _) => deck.QueueTrim());
    }

    /// <summary>Maximum eligible views, including the active view if rebuildable. Zero retains only the active view and pins.</summary>
    public int CacheCapacity { get => GetValue(CacheCapacityProperty); set => SetValue(CacheCapacityProperty, value); }

    /// <summary>How long to keep a rebuildable view after it becomes hidden.</summary>
    public TimeSpan IdleTimeout { get => GetValue(IdleTimeoutProperty); set => SetValue(IdleTimeoutProperty, value); }

    /// <summary>Opt in a view produced by a plugin factory, or veto release while a view has transient state.</summary>
    public static void SetReleaseGuard(Control view, Func<bool>? guard) => view.SetValue(ReleaseGuardProperty, guard);
    public static Func<bool>? GetReleaseGuard(Control view) => view.GetValue(ReleaseGuardProperty);
    internal static bool CanReleaseCachedView(Control view, bool defaultValue = false)
    {
        try { return GetReleaseGuard(view)?.Invoke() ?? defaultValue; }
        catch (Exception error)
        {
            Serilog.Log.ForContext<NativePageDeck>().Warning(error, "Native page {PageType} release guard failed", view.GetType().Name);
            return false;
        }
    }

    public object? ActivePage
    {
        get => GetValue(ActivePageProperty);
        set => SetValue(ActivePageProperty, value);
    }

    /// <summary>Removes a cached page view when its backing plugin or model is unloaded.</summary>
    public void RemovePage(object page)
    {
        if (!_views.Remove(page, out var view)) return;
#if DEBUG
        _pendingRefresh.Remove(page);
#endif
        if (page is PluginPageViewModel plugin) plugin.ViewReleased -= RemovePage;
        Children.Remove(view.View);
        if (page is not Control and not PluginPageViewModel) view.View.ClearValue(DataContextProperty);
        if (ReferenceEquals(_emptyWorkspaceKey, page)) _emptyWorkspaceKey = null;
    }

    /// <summary>Detaches and clears all cached page views.</summary>
    public void Clear()
    {
        foreach (var page in _views.Keys.ToArray()) RemovePage(page);
        _sweepTimer.Stop();
    }

    private void SyncActivePage()
    {
        var active = ActivePage;
        LastActivationWasWarm = active != null && _views.ContainsKey(active);
        if (active != null && !LastActivationWasWarm)
        {
            // Build before hiding the old view, in the same UI turn; no empty render frame between them.
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var view = BuildView(active);
            if (view != null && ReferenceEquals(active, ActivePage))
            {
                if (active is EmptyWorkspacePageViewModel && _emptyWorkspaceKey != null)
                    RemovePage(_emptyWorkspaceKey);
                view.IsVisible = false;
                _views.Add(active, new Entry(view));
                if (active is PluginPageViewModel plugin) plugin.ViewReleased += RemovePage;
                if (active is EmptyWorkspacePageViewModel) _emptyWorkspaceKey = active;
                Children.Add(view);
#if DEBUG
                WatchPage(active, view);
#endif
                Serilog.Log.ForContext<NativePageDeck>().Debug("Native page {PageType} built in {ElapsedMs:F1} ms",
                    view.GetType().Name, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        var now = _time.GetTimestamp();
        foreach (var (key, entry) in _views.ToArray())
        {
            var selected = ReferenceEquals(key, ActivePage);
            if (selected) { entry.HiddenSince = null; entry.Visit = ++_visit; }
            else entry.HiddenSince ??= now;
            entry.View.IsVisible = selected;
        }
        IsVisible = IsHitTestVisible = ActivePage != null && _views.ContainsKey(ActivePage);
        QueueTrim();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        QueueTrim();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _sweepTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void QueueTrim()
    {
        if (!_attached || _trimQueued) return;
        _trimQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _trimQueued = false;
            if (_attached) TrimCache();
        }, DispatcherPriority.Background);
    }

    internal void TrimCache()
    {
        _sweepTimer.Stop();
        var now = _time.GetTimestamp();
        var timeout = IdleTimeout;
        foreach (var (key, entry) in _views.ToArray())
            if (key is PluginPageViewModel { ReleasesOnDeactivation: true } plugin &&
                !ReferenceEquals(key, ActivePage) && entry.HiddenSince is { } hidden &&
                _time.GetElapsedTime(hidden, now) >= timeout)
            {
                try { plugin.TryReleaseInactiveView(); }
                catch (Exception error)
                {
                    Serilog.Log.ForContext<NativePageDeck>().Warning(error, "Native page {PageId} release retry failed", plugin.Id);
                }
            }

        // Evaluate live guards on each pass; a busy view is parked outside the LRU quota until it can be released.
        var eligible = _views.ToArray().Where(pair => pair.Key switch
        {
            PluginPageViewModel plugin => plugin.CanCacheRelease,
            Control => false, // The active-page key itself is the instance; there is no rebuild factory.
            _ => CanReleaseCachedView(pair.Value.View, defaultValue: true)
        }).ToArray();
        var remaining = eligible.Length;
        foreach (var (key, entry) in eligible.OrderBy(pair => pair.Value.Visit))
        {
            if (ReferenceEquals(key, ActivePage) || !_views.ContainsKey(key) || entry.HiddenSince is not { } hidden) continue;
            if (remaining <= CacheCapacity && _time.GetElapsedTime(hidden, now) < timeout) continue;
            if (key is PluginPageViewModel plugin)
            {
                if (!plugin.TryReleaseInactiveView(fromCache: true)) { remaining--; continue; }
            }
            else RemovePage(key);
            remaining--;
        }

        if (!_attached) return;
        var delay = TimeSpan.FromSeconds(30);
        var hasHidden = false;
        foreach (var (key, entry) in _views)
        {
            if (entry.HiddenSince is not { } hidden || key is Control or PluginPageViewModel { KeepMounted: true }) continue;
            if (key is PluginPageViewModel plugin && !plugin.HasReleasePolicy) continue;
            hasHidden = true;
            var due = timeout - _time.GetElapsedTime(hidden, now);
            if (due > TimeSpan.Zero && due < delay) delay = due;
        }
        if (!hasHidden) return;
        _sweepTimer.Interval = delay;
        _sweepTimer.Start();
    }

    internal int ReleaseHiddenPages(object? protectedPage = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        var released = 0;
        foreach (var (key, entry) in _views.ToArray())
        {
            if (ReferenceEquals(key, ActivePage) || ReferenceEquals(key, protectedPage) || entry.HiddenSince == null ||
                entry.View.IsVisible || !_views.ContainsKey(key)) continue;
            try
            {
                if (key is PluginPageViewModel plugin)
                {
                    if (plugin.TryReleaseInactiveView(fromCache: true)) released++;
                }
                else if (key is not Control && CanReleaseCachedView(entry.View, defaultValue: true))
                {
                    RemovePage(key);
                    released++;
                }
            }
            catch (Exception error)
            {
                Serilog.Log.ForContext<NativePageDeck>().Warning(error, "Hidden native page release failed");
            }
        }
        return released;
    }

    private Control? BuildView(object page)
    {
        if (page is Control control) return control;
        if (page is PluginPageViewModel plugin) return plugin.CreateView();

        var view = this.FindDataTemplate(page)?.Build(page);
        if (view != null) view.DataContext = page;
        return view;
    }
}
