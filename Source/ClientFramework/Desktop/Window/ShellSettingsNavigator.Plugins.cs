using Avalonia.Controls;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Shell;

public sealed partial class ShellSettingsNavigator
{
    private readonly Dictionary<string, (ClientSettingsGroup Source, TextBlock? Label, string? SectionId, string[] Keys)> _plugins = new();

    /// <summary>Reconcile visible registry exports without recreating unchanged pages.</summary>
    public void SetPluginGroups(IReadOnlyList<(string Owner, ClientSettingsGroup Service)> groups) =>
        SetPluginGroups(groups, null);

    /// <summary>Reconcile visible registry exports, optionally mounting plugin groups inside named Section Tabs.</summary>
    public void SetPluginGroups(IReadOnlyList<(string Owner, ClientSettingsGroup Service)> groups,
        Func<string, ClientSettingsGroup, string?>? mapSection)
    {
        var selected = Selected;
        var visible = groups.ToDictionary(pair => pair.Owner, pair => pair.Service);
        foreach (var (owner, group) in _plugins.ToArray())
        {
            var mapped = visible.TryGetValue(owner, out var current) ? mapSection?.Invoke(owner, current) : null;
            if (current != null && ReferenceEquals(current, group.Source) && mapped == group.SectionId) continue;
            foreach (var key in group.Keys)
            {
                if (Selected == key)
                {
                    _selection?.Dispose();
                    _selection = null;
                    Selected = null;
                }
                Release(_registered[key]);
                if (group.SectionId != null && _sectionTabs.TryGetValue(group.SectionId, out var tab))
                {
                    tab.Entries.RemoveAll(e => e.PageId == key);
                    _pageToSection.Remove(key);
                }
                else if (_items.TryGetValue(key, out var item))
                {
                    _menu.Children.Remove(item.Button);
                    _pages.Children.Remove(item.Body);
                    _items.Remove(key);
                    _groups.Remove(key);
                }
                _unavailable.Remove(key);
                _registered.Remove(key);
            }
            if (group.Label != null) _menu.Children.Remove(group.Label);
            _plugins.Remove(owner);
        }

        var previous = _currentGroup;
        foreach (var (owner, group) in groups.OrderBy(g => g.Service.Order).ThenBy(g => g.Owner, StringComparer.Ordinal))
        {
            if (_plugins.ContainsKey(owner) || group.Pages.Count == 0) continue;
            var keys = group.Pages.Select(p => $"{owner}/{p.Id}").ToArray();
            if (keys.Distinct().Count() != keys.Length || keys.Any(k => _items.ContainsKey(k) || _registered.ContainsKey(k)))
                throw new InvalidOperationException($"Duplicate settings page in '{owner}'.");

            var sectionId = mapSection?.Invoke(owner, group);
            if (sectionId != null && _sectionTabs.ContainsKey(sectionId))
            {
                _plugins.Add(owner, (group, null, sectionId, keys));
                for (var i = 0; i < keys.Length; i++)
                {
                    var page = group.Pages[i];
                    AddPageToSection(sectionId, keys[i], page.Title, page.Create, selfScrolling: page.SelfScrolling);
                }
                continue;
            }

            var label = Group(group.Title);
            _plugins.Add(owner, (group, label, null, keys));
            for (var i = 0; i < keys.Length; i++)
            {
                var page = group.Pages[i];
                AddPage(keys[i], page.Title, page.Create, selfScrolling: page.SelfScrolling);
            }
            // A newly enabled plugin may precede groups already mounted.
            var next = _plugins.Where(p => p.Value.Label != null)
                .OrderBy(p => p.Value.Source.Order).ThenBy(p => p.Key, StringComparer.Ordinal)
                .SkipWhile(p => p.Key != owner).Skip(1).FirstOrDefault();
            if (next.Key == null || next.Value.Label == null) continue;
            foreach (Control control in keys.Select(key => (Control)_items[key].Button).Prepend(label))
            {
                _menu.Children.Remove(control);
                _menu.Children.Insert(_menu.Children.IndexOf(next.Value.Label), control);
            }
        }
        _currentGroup = previous;
        FilterMenu();
        if (Selected == null && selected != null && (_items.ContainsKey(selected) || _pageToSection.ContainsKey(selected)))
            Select(selected);
        RefreshPages();
    }
}
