using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace Heron.ClientFramework.Shell;

/// <summary>
///     Keeps visited native pages mounted in a single <see cref="Grid"/> and switches between them by toggling
///     <see cref="Visual.IsVisible"/>. Views are created lazily on first visit and stay attached to the visual tree
///     across tab switches so Avalonia does not tear down bindings, styles, or layout, while
///     <see cref="Heron.ClientFramework.Infrastructure.NativePageActivity"/> still observes visibility changes.
/// </summary>
public sealed class NativePageDeck : Grid
{
    public static readonly StyledProperty<object?> ActivePageProperty =
        AvaloniaProperty.Register<NativePageDeck, object?>(nameof(ActivePage));

    private readonly Dictionary<object, Control> _views = new(ReferenceEqualityComparer.Instance);
    private object? _emptyWorkspaceKey;

    static NativePageDeck()
    {
        ActivePageProperty.Changed.AddClassHandler<NativePageDeck>((deck, _) => deck.SyncActivePage());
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
        if (page is PluginPageViewModel plugin) plugin.ViewReleased -= RemovePage;
        Children.Remove(view);
        if (ReferenceEquals(_emptyWorkspaceKey, page)) _emptyWorkspaceKey = null;
    }

    /// <summary>Detaches and clears all cached page views.</summary>
    public void Clear()
    {
        foreach (var page in _views.Keys)
            if (page is PluginPageViewModel plugin) plugin.ViewReleased -= RemovePage;
        Children.Clear();
        _views.Clear();
        _emptyWorkspaceKey = null;
    }

    private void SyncActivePage()
    {
        var active = ActivePage;
        if (active == null)
        {
            foreach (var entry in _views.Values) entry.IsVisible = false;
            IsVisible = false;
            IsHitTestVisible = false;
            return;
        }

        IsVisible = true;
        IsHitTestVisible = true;

        if (!_views.TryGetValue(active, out var activeView))
        {
            if (active is EmptyWorkspacePageViewModel && _emptyWorkspaceKey != null)
                RemovePage(_emptyWorkspaceKey);

            activeView = BuildView(active);
            if (activeView == null) return;

            _views[active] = activeView;
            if (active is PluginPageViewModel plugin) plugin.ViewReleased += RemovePage;
            if (active is EmptyWorkspacePageViewModel) _emptyWorkspaceKey = active;
            Children.Add(activeView);
        }

        foreach (var (key, view) in _views)
            view.IsVisible = ReferenceEquals(key, active);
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
