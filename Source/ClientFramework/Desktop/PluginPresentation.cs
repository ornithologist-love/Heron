using System;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Runtime;

namespace Heron.ClientFramework.Shell;

/// <summary>Plugin-scoped UI ports. Hiding a plugin never changes its background service lifetime.</summary>
public sealed class PluginPresentation(string owner, ClientPluginRegistry registry,
    IClientPageNavigation navigation) : IClientPageNavigation
{
    private Action<string?>? _pageChanged;
    private bool _observing;
    private bool _visible = registry.IsOwnerVisible(owner);

    public string? CurrentPageId => registry.IsOwnerVisible(owner) ? navigation.CurrentPageId : null;

    public event Action<string?>? CurrentPageChanged
    {
        add { _pageChanged += value; Observe(); }
        remove { _pageChanged -= value; UnobserveIfUnused(); }
    }

    public void NavigateToPage(string pageId)
    {
        if (registry.IsOwnerVisible(owner)) navigation.NavigateToPage(pageId);
    }

    private void Observe()
    {
        if (_observing) return;
        _visible = registry.IsOwnerVisible(owner);
        registry.Changed += VisibilityChanged;
        navigation.CurrentPageChanged += PageChanged;
        _observing = true;
    }

    private void UnobserveIfUnused()
    {
        if (!_observing || _pageChanged != null) return;
        registry.Changed -= VisibilityChanged;
        navigation.CurrentPageChanged -= PageChanged;
        _observing = false;
    }

    private void PageChanged(string? pageId)
    {
        if (registry.IsOwnerVisible(owner)) _pageChanged?.Invoke(pageId);
    }

    private void VisibilityChanged()
    {
        var visible = registry.IsOwnerVisible(owner);
        if (_visible == visible) return;
        _visible = visible;
        _pageChanged?.Invoke(CurrentPageId);
    }
}
