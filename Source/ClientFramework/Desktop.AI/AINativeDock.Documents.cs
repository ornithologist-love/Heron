using Heron.ClientFramework.Abstractions;
using HeronAI.Facade;

namespace Heron.ClientFramework.AI;

public sealed partial class AINativeDock
{
    private string? FindDocument(string owner, string path)
    {
        var fullPath = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _saved.Values.FirstOrDefault(tab => tab.DocumentOwner == owner &&
            string.Equals(tab.Path, fullPath, comparison))?.Id;
    }

    private void OpenPluginDocument(string owner, string? paneId, string? path)
    {
        if (_disposed || _pluginTabs?.Documents.FirstOrDefault(item => item.Owner == owner).Documents is not { } provider) return;
        if (path != null && FindDocument(owner, path) is { } existing && TryActivateExistingTab(existing)) return;

        // The slot survives Save As, pane moves and plugin reloads. Only its file identity changes.
        var id = _tree.NextId("document");
        var view = new PluginDockTab(owner, () => CloseTab(id));
        _tabs[id] = AIDockTab.Native(id, provider.Title, "plugin", view);
        _saved[id] = new SavedTab(id, provider.Title, "plugin", path == null ? null : Path.GetFullPath(path),
            null, null, null, DocumentOwner: owner);
        _tree.OpenTab(id, paneId);
        _activePaneId = _tree.FindLeafWithTab(id)?.Id;
        BindDocument(id, view, provider, false);
        Render();
        SaveLayout();
    }

    private void BindDocument(string id, PluginDockTab view, ClientPluginDocuments? provider, bool throwOnError)
    {
        var saved = _saved[id];
        var owner = view.Owner;
        _saved[id] = saved with { DocumentOwner = owner };
        view.RefreshDocument(provider, new ClientDocumentContext(saved.Path,
            path => OpenPluginDocument(owner, _tree.FindLeafWithTab(id)?.Id, path),
            path => FindDocument(owner, path) is { } other && other != id,
            (path, title, _) =>
            {
                var previous = _saved[id];
                var updated = previous with { Path = path == null ? null : Path.GetFullPath(path), Title = title };
                if (previous == updated) return;
                _saved[id] = updated;
                UpdatePluginHeader(id);
                SaveLayout();
            },
            () => CloseTab(id)), throwOnError);
    }

    private void UpdatePluginHeader(string id)
    {
        if (_tree.FindLeafWithTab(id) is { } leaf && _panes.TryGetValue(leaf.Id, out var pane) &&
            TabFor(id) is { } header) pane.UpdateTabHeader(header);
    }
}
