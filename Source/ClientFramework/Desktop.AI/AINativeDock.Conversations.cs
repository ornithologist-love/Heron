using System.Text.Json;
using Avalonia.Controls;
using FluentIcons.Common;
using HeronAI.Facade;
using Microsoft.Extensions.Logging;

namespace Heron.ClientFramework.AI;

public sealed partial class AINativeDock
{
    private readonly DockConversationTabs _conversations;
    private readonly Dictionary<string, (string? Title, string? Provider)> _headers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Border> _inactive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DockConversationView> _splitViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _newSessionPanes = new(StringComparer.Ordinal);
    private string[]? _registered;
    private string? _selecting;
    private int _selectionVersion;

    internal IEnumerable<AIView> SplitPages => _splitViews.Values.Select(view => view.Page);
    internal event Action<AIView>? SplitPageReady;

    private void ActivateTab(string paneID, string id)
    {
        _tree.Activate(paneID, id);
        _activePaneId = paneID;
        _conversations.Select(id);
        Render();
        SaveLayout();
    }

    private async Task CreateConversationAsync(string paneID)
    {
        try
        {
            var created = await _runtime.WorkspaceActionAsync("create", new { fresh = true });
            if (_disposed || created.GetString() is not { Length: > 0 } id) return;
            _newSessionPanes[id] = paneID;
            try { await _conversation.OpenSessionAsync(id); }
            finally { _newSessionPanes.Remove(id); }
        }
        catch (Exception error) { _logger.LogWarning(error, "Could not create a conversation tab"); }
    }

    private void OnConversationRequested()
    {
        if (_disposed || _conversation.DockSessionID is not { } sessionID) return;
        var id = DockConversationTabs.Tab(sessionID);
        if (id != ConversationTabId || _tree.FindLeafWithTab(id)?.Active != id)
            OpenConversation(_newSessionPanes.GetValueOrDefault(sessionID) ?? _tree.FindLeafWithTab(ConversationTabId)?.Id ?? _activePaneId);
        if (_tree.FindFloatWithTab(id) is { } window && _floats.TryGetValue(window.Id, out var floating))
            floating.Activate();
    }

    private void OnConversationReady()
    {
        _registered = null;
        _selecting = null;
        _selectionVersion++;
        if (ConversationTabId == ConversationKind && _tree.FindLeafWithTab(ConversationKind) != null &&
            _conversation.DockSessionID is { } initial)
        {
            _conversations.Open(initial, preserveActive: true);
            Render();
            SaveLayout();
        }
        else SyncConversationSelection();
        OnConversationHeaderChanged();
    }

    private void OnDockSessionChanged(string? sessionID)
    {
        _ = SyncTerminalsToWorkspaceAsync();
        if (_disposed || !_conversation.IsReady || sessionID == null || _selecting != null) return;
        if (DockConversationTabs.Tab(sessionID) == ConversationTabId) return;
        // A hidden workspace bridge can restore its selection after the last tab was closed.
        if (!_conversations.OpenIDs.Any()) return;
        OnConversationRequested();
    }

    private void OnConversationHeaderChanged()
    {
        if (_conversation.DockSessionID is { } id)
            UpdateConversationHeader(DockConversationTabs.Tab(id), _conversation.DockSessionTitle, _conversation.DockSessionProvider);
    }

    private void UpdateConversationHeader(string id, string? title, string? provider)
    {
        if (_tree.FindLeafWithTab(id) is not { } leaf) return;
        if (_headers.TryGetValue(id, out var previous) && previous == (title, provider)) return;
        _headers[id] = (title, provider);
        if (_panes.TryGetValue(leaf.Id, out var pane)) pane.UpdateTabHeader(ConversationHeader(id));
    }

    private void OnDockTabsChanged(JsonElement tabs)
    {
        static string? Text(JsonElement item, string name, int limit) =>
            item.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
            property.GetString() is { Length: > 0 } text && text.Length <= limit ? text : null;
        var removed = false;
        foreach (var item in tabs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "sessionId", 256) is not { } sessionID) continue;
            var id = DockConversationTabs.Tab(sessionID);
            if (item.TryGetProperty("removed", out var flag) && flag.ValueKind == JsonValueKind.True)
            {
                _conversations.Close(id);
                removed = true;
            }
            else UpdateConversationHeader(id, Text(item, "title", 256), Text(item, "provider", 64));
        }
        if (!removed) return;
        Render();
        SaveLayout();
    }

    private void SyncConversationSelection()
    {
        if (!_conversation.IsReady || _disposed) return;
        var ids = _conversations.OpenIDs.Select(DockConversationTabs.Session).OfType<string>().ToArray();
        if (_registered == null || !_registered.SequenceEqual(ids))
        {
            _registered = ids;
            _ = RegisterTabsAsync(ids);
        }
        var target = DockConversationTabs.Session(ConversationTabId);
        if (target == null || target == _selecting || (_selecting == null && target == _conversation.DockSessionID)) return;
        _selecting = target;
        _ = SelectConversationAsync(target, ++_selectionVersion);
    }

    private async Task RegisterTabsAsync(string[] ids)
    {
        try { await _conversation.RequestPresentationAsync("dock-tabs", ids); }
        catch (Exception error)
        {
            if (ReferenceEquals(_registered, ids)) _registered = null;
            _logger.LogWarning(error, "Could not synchronize open conversation tabs");
        }
    }

    private async Task SelectConversationAsync(string target, int version)
    {
        try
        {
            var result = await _conversation.RequestPresentationAsync("dock-select", target);
            if (_disposed || version != _selectionVersion) return;
            if (result.ValueKind == JsonValueKind.False) ForceCloseTab(DockConversationTabs.Tab(target));
        }
        catch (Exception error) { _logger.LogWarning(error, "Could not select conversation tab"); }
        finally
        {
            if (!_disposed && version == _selectionVersion)
            {
                _selecting = null;
                ApplyTabVisibility();
            }
        }
    }

    // Tabs in the same pane reuse the workspace WebView. Only concurrently visible
    // conversations in other panes need another native browser surface.
    private void SyncConversationViews()
    {
        var open = _conversations.OpenIDs.ToHashSet(StringComparer.Ordinal);
        var split = _tree.AllLeaves().Select(leaf => leaf.Active).OfType<string>()
            .Where(id => id != ConversationTabId && open.Contains(id)).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _headers.Keys.Except(open).ToArray()) _headers.Remove(id);
        foreach (var id in _inactive.Keys.Except(open).ToArray()) _inactive.Remove(id);
        foreach (var id in _splitViews.Keys.Except(split).ToArray())
        {
            _splitViews[id].Dispose();
            _splitViews.Remove(id);
        }
        foreach (var id in split)
        {
            if (_splitViews.ContainsKey(id) || DockConversationTabs.Session(id) is not { } sessionID) continue;
            var view = new DockConversationView(_runtime, sessionID, _logger);
            view.Page.PresentationReady += () => SplitPageReady?.Invoke(view.Page);
            view.Page.DockOpenRequested += OnDockOpen;
            view.Page.DockCloseRequested += () => CloseTab(id);
            view.SessionRequested += next =>
            {
                _conversations.Open(next);
                Render();
                SaveLayout();
            };
            _splitViews.Add(id, view);
        }
    }

    private AIDockPaneTab ConversationHeader(string id)
    {
        var (title, provider) = _headers.GetValueOrDefault(id);
        var label = title ?? Tr("sidebar.newSession");
        if (id == ConversationTabId)
            return new(id, label, _conversationContent, visible => _conversation.Browser.IsVisible =
                visible && _conversation.IsReady && (id == ConversationKind || DockConversationTabs.Session(id) == _conversation.DockSessionID),
                Icon.Chat, Provider: provider);
        if (_splitViews.TryGetValue(id, out var view))
            return new(id, label, view, view.SetSurfaceVisible, Icon.Chat, Provider: provider);
        if (!_inactive.TryGetValue(id, out var empty)) _inactive[id] = empty = new Border();
        return new(id, label, empty, _ => { }, Icon.Chat, Provider: provider);
    }
}
