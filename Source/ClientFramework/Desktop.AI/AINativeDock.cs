using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using HeronAI.Facade;
using Heron.ClientControls.Tabs;
using Heron.ClientFramework.Abstractions;
using Heron.ClientControls.Chrome;
using Avalonia.Threading;

namespace Heron.ClientFramework.AI;

/// <summary>Snapshot of a single file change in a commit for host-provided diff viewers.</summary>
public sealed record AICommitDiffInput(string Path, string OldTitle, string NewTitle, string Before, string After);

/// <summary>Desktop dock shell: conversation and tool tabs share Heron workspace tabs.</summary>
public sealed partial class AINativeDock : UserControl, IDisposable
{
    private const string ConversationKind = DockConversationTabs.Empty;
    private string ConversationTabId => _conversations.Current;
    private static readonly (string Type, string Title)[] ToolChoices =
    [
        ("editor", "文件"),
        ("git", "更改"),
        ("terminal-bottom", "终端"),
        ("subagent", Tr("tasks.title")),
        ("codex-history", Tr("sidebar.history")),
    ];

    private readonly AIRuntime _runtime;
    private readonly ILogger _logger;
    private readonly AIView _conversation;
    private readonly Control _conversationContent;
    private readonly AIDockTabFactory _factory;
    private readonly DockTree _tree = new() { Root = new DockLeaf(ConversationKind, [ConversationKind], ConversationKind) };
    private readonly Dictionary<string, AIDockTab> _tabs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SavedTab> _saved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _ephemeralPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AIDockPaneView> _panes = new(StringComparer.Ordinal);
    private Func<AICommitDiffInput, Control>? _createCommitDiff;
    private readonly Dictionary<string, Window> _floats = new(StringComparer.Ordinal);
    private readonly DockLayoutPanel _root = new();
    private readonly Dictionary<string, DockLayoutPanel> _floatLayouts = new(StringComparer.Ordinal);
    private string? _activePaneId;
    private string? _lastTerminalProfile;
    private AIDockPaneView? _dropPane;
    private bool _conversationMounted;
    private bool _disposed;
    private int _terminalSync;

    public AINativeDock(AIRuntime runtime, AIView conversation, Control? conversationLoading = null, ILogger? logger = null)
    {
        _runtime = runtime;
        _logger = logger ?? NullLogger.Instance;
        _conversation = conversation;
        _conversations = new DockConversationTabs(_tree);
        _conversationContent = conversationLoading == null ? conversation : new Grid { Children = { conversation, conversationLoading } };
        _factory = new AIDockTabFactory(runtime);
        _conversation.DockOpenRequested += OnDockOpen;
        _conversation.DockCloseRequested += OnConversationClose;
        _conversation.DockConversationRequested += OnConversationRequested;
        _conversation.DockSessionChanged += OnDockSessionChanged;
        _conversation.DockTabsChanged += OnDockTabsChanged;
        _conversation.PresentationReady += OnConversationReady;
        _conversation.DockSessionPresentationChanged += OnConversationHeaderChanged;
        _conversation.LoadStateChanged += OnConversationLoadStateChanged;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        _root.SplitResized += OnSplitResized;
        _root.SplitResizeCompleted += SaveLayout;
        Content = _root;
        RestoreLayout();
        Render();
        AttachedToVisualTree += (_, _) =>
        {
            if (!_disposed && _tree.Floats.Count > 0) Render();
        };
        DetachedFromVisualTree += (_, _) => SaveLayout();
        _ = SyncTerminalsToWorkspaceAsync();
#if DEBUG
        Heron.ClientControls.ViewHotReload.Observe(this, RefreshDockChrome, typeof(AIDockPaneView), typeof(DockChrome));
#endif
    }

#if DEBUG
    private void RefreshDockChrome()
    {
        if (_disposed) return;
        // Render also reconciles floating windows and can reparent and reload the conversation WebView.
        foreach (var leaf in _tree.AllLeaves())
        {
            if (!_panes.TryGetValue(leaf.Id, out var pane)) continue;
            foreach (var tab in TabsFor(leaf)) pane.UpdateTabHeader(tab);
        }
        _root.InvalidateMeasure();
        foreach (var panel in _floatLayouts.Values) panel.InvalidateMeasure();
    }
#endif

    public AIView Conversation => _conversation;
#if DEBUG
    // Hidden tabs can still own unsaved buffers, running imports or native processes.
    internal bool CanReloadForDevelopment => _floats.Count == 0 &&
        !_tabs.Values.Any(tab => tab.View is AILocalTerminal { IsRunning: true }
            or AIWorkspaceDocument { CanReloadForDevelopment: false }
            or AIWorkspaceFiles { CanReloadForDevelopment: false }
            or AgentHistoryView { CanReloadForDevelopment: false }
            or PluginDockTab { CanReloadForDevelopment: false });
#endif

    public async Task ReloadAsync(CancellationToken token = default)
    {
        await _conversation.ReloadRuntimeAsync(token);
        foreach (var view in _splitViews.Values.ToArray()) await view.Page.ReloadRuntimeAsync(token);
        foreach (var tab in _tabs.Values) await tab.ReloadAsync(token);
    }

    public async Task RecreateAsync(CancellationToken token = default)
    {
        await _conversation.RecreateBrowserAsync(token);
        foreach (var view in _splitViews.Values.ToArray()) await view.Page.RecreateBrowserAsync(token);
        foreach (var tab in _tabs.Values) await tab.ReloadAsync(token);
    }

    private void OnDockOpen(AIDockOpenRequest request) => _ = SafeOpenAsync(request);
    private void OnConversationClose() => CloseTab(ConversationTabId);

    private async Task SafeOpenAsync(AIDockOpenRequest request)
    {
        try { await OpenAsync(request); }
        catch (Exception error) { _logger.LogWarning(error, "Dock tab open failed for {Type}", request.Type); }
    }

    private void OnConversationLoadStateChanged()
    {
        ApplyTabVisibility();
        _ = SyncTerminalsToWorkspaceAsync();
    }

    private async Task OpenAsync(AIDockOpenRequest request, string? paneId = null, string? terminalProfile = null)
    {
        if (_disposed) return;
        var isFileTree = IsFileTree(request);
        var isTerminal = request.Type == "terminal-bottom";
        var followsConversation = request.Type is "subagent" or "codex-history";
        var sessionId = isTerminal ? null : request.SessionId ?? _conversation.DockSessionID;
        if (string.IsNullOrEmpty(sessionId) && !isFileTree && !isTerminal && !followsConversation)
        {
            try
            {
                var selection = await _conversation.RequestPresentationAsync("selection");
                sessionId = selection.TryGetProperty("sessionId", out var sessionProperty) ? sessionProperty.GetString() : null;
            }
            catch (Exception) { }
        }
        if (string.IsNullOrEmpty(sessionId) && request.Type is not "browser" && !isFileTree && !isTerminal && !followsConversation) return;
        if (_disposed) return;

        var id = isTerminal ? "terminal-bottom:" + Guid.NewGuid().ToString("N") : AIDockTabFactory.ResolveId(request);
        if (DockConversationTabs.IsConversation(id)) return;
        var title = isTerminal ? "终端" : AIDockTabFactory.ResolveTitle(request);
        string? terminalDirectory = null;
        if (isTerminal)
        {
            terminalProfile ??= _lastTerminalProfile;
            terminalDirectory = await ResolveWorkspaceDirectoryAsync();
            if (_disposed) return;
        }
        if (!_tabs.ContainsKey(id))
        {
            var tab = _tabs[id] = CreateDockTab(request, sessionId, id, title, terminalProfile, terminalDirectory);
            if (tab.View is AILocalTerminal terminal)
            {
                _lastTerminalProfile = terminal.ProfileID;
                _saved[id] = new SavedTab(id, terminal.TabTitle, request.Type, null, null, null, null,
                    terminal.ProfileID, terminal.WorkingDirectory);
            }
            else
            {
                _saved[id] = new SavedTab(id, title, request.Type, request.Path, request.Url, followsConversation ? null : sessionId, request.Line);
            }
        }
        else if (_tabs[id].View is AIWorkspaceDocument document) document.RevealLine(request.Line);
        if (request.Type == "codex-history" && _tree.FindLeafWithTab(id) == null)
        {
            // The picker stays visible beside the conversation, including when opened from its '+' menu.
            if (_tree.FindLeafWithTab(ConversationTabId) == null) _tree.OpenTab(ConversationTabId, paneId);
            var conversation = _tree.FindLeafWithTab(ConversationTabId)!;
            var root = _tree.FindFloatWithTab(ConversationTabId)?.Tree ?? _tree.Root;
            var right = RightOfConversation(root);
            _tree.OpenTab(id, right?.Id ?? conversation.Id);
            if (right == null) _tree.MoveTab(id, conversation.Id, DockDropZone.Right);
            _tree.Activate(conversation.Id, ConversationTabId);
        }
        else _tree.OpenTab(id, paneId ?? _activePaneId);
        _activePaneId = _tree.FindLeafWithTab(id)?.Id;
        Render();
        SaveLayout();
    }

    private DockLeaf? RightOfConversation(DockNode node)
    {
        if (node is not DockSplit split) return null;
        for (var i = 0; i < split.Children.Count; i++)
        {
            var child = split.Children[i];
            if (!Leaves(child).Any(leaf => leaf.Tabs.Contains(ConversationTabId))) continue;
            if (split.Horizontal && i + 1 < split.Children.Count) return Leaves(split.Children[^1]).FirstOrDefault();
            return RightOfConversation(child);
        }
        return null;
    }

    private async Task<string?> ResolveWorkspaceDirectoryAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var sessionId = _conversation.DockSessionID;
            if (string.IsNullOrEmpty(sessionId))
                sessionId = await ReadSelectedSessionAsync(cts.Token);
            if (!string.IsNullOrEmpty(sessionId))
            {
                try
                {
                    var result = await _runtime.DockFileAsync("session.cwd", new { sessionId }, cts.Token);
                    if (ExistingDirectory(result["cwd"]?.GetValue<string>()) is { } cwd) return cwd;
                }
                catch (Exception) { }
            }
            return await ResolveWorkspaceFromBootstrapAsync(sessionId, cts.Token);
        }
        catch (Exception) { return null; }
    }

    private async Task<string?> ReadSelectedSessionAsync(CancellationToken token)
    {
        try
        {
            var snapshot = await _runtime.ReadWorkspaceAsync(token);
            return snapshot["layout"]?["nativeView"]?["selected"]?.GetValue<string>();
        }
        catch (Exception) { return null; }
    }

    private async Task<string?> ResolveWorkspaceFromBootstrapAsync(string? sessionId, CancellationToken token)
    {
        var snapshot = await _runtime.ReadWorkspaceAsync(token);
        sessionId ??= snapshot["layout"]?["nativeView"]?["selected"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(sessionId) && snapshot["chats"] is JsonArray chats)
        {
            foreach (var chat in chats)
            {
                var id = NodeText(chat, "id", "ID");
                if (!string.Equals(id, sessionId, StringComparison.Ordinal)) continue;
                if (ExistingDirectory(NodeText(chat, "workspace", "Workspace")) is { } path) return path;
            }
        }
        return null;
    }

    private static string? ExistingDirectory(string? path) =>
        path is { Length: > 0 } && Directory.Exists(path) ? path : null;

    private static string? NodeText(JsonNode? node, params string[] names)
    {
        if (node is JsonObject obj)
        {
            foreach (var name in names)
                if (obj[name]?.GetValue<string>() is { Length: > 0 } value) return value;
            return null;
        }
        return node?.GetValue<string>() is { Length: > 0 } text ? text : null;
    }

    private async Task SyncTerminalsToWorkspaceAsync()
    {
        if (_disposed) return;
        var generation = ++_terminalSync;
        var workspace = await ResolveWorkspaceDirectoryAsync();
        if (_disposed || generation != _terminalSync) return;
        var changed = false;
        foreach (var (id, tab) in _tabs.ToArray())
        {
            if (tab.View is not AILocalTerminal terminal) continue;
            var next = TerminalWorkspace.Resolve(terminal.WorkingDirectory, workspace);
            if (next != null && !TerminalWorkspace.Same(next, terminal.WorkingDirectory))
            {
                await terminal.MoveToDirectoryAsync(next);
                changed = true;
            }
            else terminal.EnsureStarted();
            if (_saved.TryGetValue(id, out var saved))
            {
                _saved[id] = saved with
                {
                    Title = terminal.TabTitle,
                    TerminalProfile = terminal.ProfileID,
                    TerminalDirectory = terminal.WorkingDirectory,
                };
            }
        }
        if (changed || workspace != null) SaveLayout();
    }

    private static bool IsFileTree(AIDockOpenRequest request) => request.Type == "editor" && string.IsNullOrEmpty(request.Path);

    private AIDockTab CreateDockTab(AIDockOpenRequest request, string? sessionID, string id, string title,
        string? terminalProfile = null, string? terminalDirectory = null, bool autoStartTerminal = true)
    {
        if (request.Type == "terminal-bottom")
        {
            var terminal = new AILocalTerminal(terminalProfile, terminalDirectory, autoStartTerminal);
            terminal.NewTerminalRequested += (profile, directory) =>
            {
                _ = OpenAsync(new AIDockOpenRequest("terminal-bottom", null, null, null, null, null, null),
                    _tree.FindLeafWithTab(id)?.Id, profile);
            };
            terminal.ProfileChanged += () =>
            {
                _lastTerminalProfile = terminal.ProfileID;
                if (_saved.TryGetValue(id, out var saved))
                {
                    _saved[id] = saved with { Title = terminal.TabTitle, TerminalProfile = terminal.ProfileID };
                    SaveLayout();
                }
                if (_tree.FindLeafWithTab(id) is { } leaf && _panes.TryGetValue(leaf.Id, out var pane) && TabFor(id) is { } header)
                    pane.UpdateTabHeader(header);
            };
            terminal.DirectoryChanged += directory =>
            {
                if (_saved.TryGetValue(id, out var saved))
                {
                    _saved[id] = saved with { TerminalDirectory = directory };
                    SaveLayout();
                }
            };
            return AIDockTab.Native(id, title, request.Type, terminal);
        }
        if (request.Type == "git") return AIDockTab.Native(id, title, request.Type,
            new AIGitView(_runtime, _conversation, sessionID,
                () => _createCommitDiff,
                TryActivateExistingTab,
                (diffId, diffTitle, filePath, view) => OpenCommitDiffTab(id, diffId, diffTitle, filePath, view)));
        if (request.Type == "codex-history") return AIDockTab.Native(id, Tr("sidebar.history"), request.Type,
            new AgentHistoryView(_runtime, _conversation));
        if (request.Type == "subagent") return AIDockTab.Native(id, Tr("tasks.title"), request.Type,
            new AIOrchestrationView(_runtime, _conversation, _conversation.DockSessionID ?? sessionID));
        if (request.Type == "editor" && request.Path is { Length: > 0 } path)
            return AIDockTab.Native(id, title, request.Type, new AIWorkspaceDocument(_runtime, sessionID, path, request.Line));
        return IsFileTree(request) ? AIDockTab.Native(id, title, request.Type, new AIWorkspaceFiles(_runtime, _conversation, sessionID,
            file => OpenFileFromTreeAsync(id, file), () =>
            {
                OpenConversation(_tree.FindLeafWithTab(ConversationTabId)?.Id ?? _tree.FindLeafWithTab(id)?.Id);
                return Task.CompletedTask;
            })) : _factory.Create(request, sessionID, id, title, () => CloseTab(id));
    }

    private Task OpenFileFromTreeAsync(string treeID, AIDockOpenRequest file)
    {
        var source = _tree.FindLeafWithTab(treeID);
        var target = _tree.FindLeafWithTab(ConversationTabId);
        return OpenAsync(file, target?.Id ?? source?.Id);
    }

    private void Render()
    {
        SyncConversationViews();
        var layouts = _tree.Floats.ToArray();
        var activePanes = _tree.AllLeaves().ToDictionary(leaf => leaf.Id, StringComparer.Ordinal);
        var previousParents = _panes.ToDictionary(entry => entry.Key, entry => entry.Value.Parent, StringComparer.Ordinal);
        var conversationParent = _conversationContent.Parent;
        var conversationHadRoot = TopLevel.GetTopLevel(_conversationContent) != null;
        // The sidebar uses the same presentation bridge even when no conversation tab is visible.
        var conversationLeaf = _tree.FindLeafWithTab(ConversationTabId);
        var conversationTarget = conversationLeaf?.Id ??
            activePanes.Keys.FirstOrDefault(id => _panes.TryGetValue(id, out var pane) && ReferenceEquals(conversationParent, pane.TabBody)) ??
            Leaves(_tree.Root).First().Id;
        Control? Retained(string id) => conversationLeaf == null && id == conversationTarget ? _conversationContent : null;
        var conversationNeedsRefresh = (conversationHadRoot || _conversationMounted) &&
            (!_panes.TryGetValue(conversationTarget, out var before) || !ReferenceEquals(conversationParent, before.TabBody));
        var mainIds = Leaves(_tree.Root).Select(leaf => leaf.Id).ToHashSet(StringComparer.Ordinal);
        _root.RemoveObsoletePanes(mainIds);
        foreach (var (id, panel) in _floatLayouts)
        {
            var layout = layouts.FirstOrDefault(item => item.Id == id);
            panel.RemoveObsoletePanes(layout == null ? new HashSet<string>() : Leaves(layout.Tree).Select(leaf => leaf.Id).ToHashSet(StringComparer.Ordinal));
        }
        foreach (var (id, pane) in _panes)
        {
            if (activePanes.TryGetValue(id, out var leaf)) pane.RemoveObsoleteViews(TabsFor(leaf), Retained(id));
            else pane.RemoveObsoleteViews([]);
        }
        foreach (var id in _panes.Keys.Where(id => !activePanes.ContainsKey(id)).ToArray()) _panes.Remove(id);
        _root.SetLayout(_tree.Root, RenderLeaf);
        SyncFloats(layouts);
        foreach (var leaf in activePanes.Values)
            if (_panes.TryGetValue(leaf.Id, out var pane))
                pane.SyncTabs(TabsFor(leaf), leaf.Active, Retained(leaf.Id));
        _conversationMounted = true;
        if (previousParents.TryGetValue(conversationTarget, out var previousParent) &&
            previousParent != null && _panes.TryGetValue(conversationTarget, out var targetPane) &&
            !ReferenceEquals(previousParent, targetPane.Parent))
            conversationNeedsRefresh = true;
        ApplyTabVisibility();
        if (!conversationNeedsRefresh) SyncConversationSelection();
        if (conversationNeedsRefresh)
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                if (_disposed || TopLevel.GetTopLevel(_conversation) == null) return;
                // A new native adapter was already created on reattachment.
                try { await _conversation.ReloadRuntimeAsync(); }
                catch (Exception error) { _logger.LogWarning(error, "Moved conversation WebView could not reload"); }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnSplitResized(string splitId, int index, double delta)
    {
        _tree.Resize(splitId, index, delta);
        _root.SetLayout(_tree.Root, RenderLeaf);
        foreach (var state in _tree.Floats)
            if (_floatLayouts.TryGetValue(state.Id, out var panel)) panel.SetLayout(state.Tree, RenderLeaf);
    }

    private Control RenderLeaf(DockLeaf leaf)
    {
        if (!_panes.TryGetValue(leaf.Id, out var pane))
        {
            pane = new AIDockPaneView(leaf.Id);
            pane.AddRequested += OnAddRequested;
            pane.TabActivated += id => ActivateTab(pane.PaneId, id);
            pane.TabClosed += CloseTab;
            pane.TabDragMoved += OnTabDragMoved;
            pane.TabDragCompleted += OnTabDragCompleted;
            pane.TabDragCancelled += OnTabDragCancelled;
            pane.TabOrderChanged += order =>
            {
                for (var i = 0; i < order.Count; i++) _tree.Reorder(pane.PaneId, order[i], i);
                SaveLayout();
            };
            _panes[leaf.Id] = pane;
        }

        pane.Tag = leaf.Id;
        return pane;
    }

    private void OnAddRequested(AIDockPaneView pane, Control anchor)
    {
        _activePaneId = pane.PaneId;
        ShowChooser(pane, anchor);
    }

    private IClientTabCatalog? _pluginTabs;

    public void ConnectPluginTabs(IClientTabCatalog catalog)
    {
        if (_pluginTabs != null) _pluginTabs.Changed -= OnPluginTabsChanged;
        _pluginTabs = catalog;
        catalog.Changed += OnPluginTabsChanged;
        RefreshPluginTabs(throwOnError: false);
    }

    public void ConnectCommitDiff(Func<AICommitDiffInput, Control> factory) => _createCommitDiff = factory;

    private bool TryActivateExistingTab(string tabId)
    {
        if (_disposed || !_tabs.ContainsKey(tabId)) return false;
        if (_tree.FindLeafWithTab(tabId) is { } leaf)
        {
            _tree.Activate(leaf.Id, tabId);
            _activePaneId = leaf.Id;
            Render();
            SaveLayout();
            if (_tree.FindFloatWithTab(tabId) is { } window && _floats.TryGetValue(window.Id, out var floating))
                floating.Activate();
            return true;
        }
        return false;
    }

    private void OpenCommitDiffTab(string sourceTabId, string tabId, string title, string filePath, Control view)
    {
        if (_disposed) { (view as IDisposable)?.Dispose(); return; }
        // A working tree or index preview can change while its tab is open.
        if (_tabs.Remove(tabId, out var previous)) previous.Dispose();
        _tabs[tabId] = AIDockTab.Native(tabId, title, "git-diff", view);
        _ephemeralPaths[tabId] = filePath;
        if (previous != null && TryActivateExistingTab(tabId)) return;
        var source = _tree.FindLeafWithTab(sourceTabId);
        var target = _tree.FindLeafWithTab(ConversationTabId);
        _tree.OpenTab(tabId, target?.Id ?? source?.Id ?? _activePaneId);
        _activePaneId = _tree.FindLeafWithTab(tabId)?.Id;
        Render();
        SaveLayout();
    }

    private void OnPluginTabsChanged() => RefreshPluginTabs(throwOnError: true);

    private void RefreshPluginTabs(bool throwOnError)
    {
        var entries = _pluginTabs!.Tabs;
        var documents = _pluginTabs.Documents;
        foreach (var tab in _tabs.Values.ToArray())
        {
            if (tab.View is not PluginDockTab plugin) continue;
            var entry = entries.FirstOrDefault(item => string.Equals(item.Owner, plugin.Owner, StringComparison.OrdinalIgnoreCase)).Tab;
            var provider = documents.FirstOrDefault(item => item.Owner == plugin.Owner).Documents;
            if (_saved[tab.Id].DocumentOwner != null || (entry == null && provider != null))
                BindDocument(tab.Id, plugin, provider, throwOnError);
            else plugin.Refresh(entry, throwOnError);
            UpdatePluginHeader(tab.Id);
        }
    }

    private IEnumerable<MenuEntry> PluginChoices(string paneId)
    {
        if (_pluginTabs == null) yield break;
        foreach (var (owner, entry) in _pluginTabs.Tabs)
            yield return new MenuEntry(entry.Title, PluginDockTab.ParseIcon(entry.Icon), () => OpenPluginTab(owner, paneId));
        foreach (var (owner, entry) in _pluginTabs.Documents)
            yield return new MenuEntry(entry.Title, PluginDockTab.ParseIcon(entry.Icon), () => OpenPluginDocument(owner, paneId, null));
    }

    private void OpenPluginTab(string owner, string paneId)
    {
        if (_disposed || _pluginTabs?.Tabs.FirstOrDefault(item => item.Owner == owner).Tab is not { } entry) return;
        var id = "plugin:" + owner;
        if (!_tabs.ContainsKey(id))
        {
            var view = new PluginDockTab(owner, () => ForceCloseTab(id));
            view.Refresh(entry);
            _tabs[id] = AIDockTab.Native(id, entry.Title, "plugin", view);
            _saved[id] = new SavedTab(id, entry.Title, "plugin", null, null, null, null);
        }
        _tree.OpenTab(id, paneId);
        _activePaneId = _tree.FindLeafWithTab(id)?.Id;
        Render();
        SaveLayout();
        if (_tree.FindFloatWithTab(id) is { } window && _floats.TryGetValue(window.Id, out var floating))
            floating.Activate();
    }

    private sealed record MenuEntry(string Title, Icon Symbol, Action Execute, MenuEntry[]? Submenu = null, bool Selected = false,
        Control? Identity = null);

    private void ShowChooser(AIDockPaneView pane, Control anchor)
    {
        var shells = AILocalTerminal.Discover();
        var choices = ChooserChoices().Select(choice =>
        {
            var submenu = choice.Type == "terminal-bottom" && shells.Length > 1
                ? shells.Select(shell => new MenuEntry(shell.Name, default, () =>
                    _ = OpenAsync(new AIDockOpenRequest("terminal-bottom", shell.Name, null, null, null, null, null),
                        pane.PaneId, shell.ID), Identity: shell.CreateIcon())).ToArray()
                : null;
            return new MenuEntry(choice.Title, IconFor(choice.Type), () =>
            {
                if (choice.Type == ConversationKind) _ = CreateConversationAsync(pane.PaneId);
                else _ = OpenAsync(new AIDockOpenRequest(choice.Type, choice.Title, null, null, null, null, null), pane.PaneId);
            }, submenu, Identity: choice.Type == "terminal-bottom"
                ? (shells.FirstOrDefault(shell => shell.ID == _lastTerminalProfile) ?? shells.FirstOrDefault())?.CreateIcon()
                : null);
        });
        var leaf = _tree.FindLeaf(pane.PaneId);
        // An icon-only tab still needs a way to identify it by its full title,
        // even when every tab fits and there is no scroll overflow.
        // In the normal case '+' remains a short menu for opening tools.
        var tabs = leaf != null && (pane.Strip.HasCompressedTabs || pane.Strip.HasTabOverflow) ? TabsFor(leaf).Select(tab =>
            new MenuEntry(tab.Title, tab.Icon, () =>
            {
                ActivateTab(pane.PaneId, tab.Id);
                pane.FocusSelectedHeader();
            }, Selected: tab.Id == leaf.Active, Identity: tab.CreateIdentity())).ToArray() : [];
        ShowMenu(pane, anchor, choices.Concat(PluginChoices(pane.PaneId)), tabs);
    }

    private static void ShowMenu(AIDockPaneView pane, Control anchor,
        IEnumerable<MenuEntry> items, IReadOnlyList<MenuEntry> tabs)
    {
        var list = new StackPanel { Spacing = 2 };
        foreach (var item in items) list.Children.Add(CreateItem(item));
        if (tabs.Count > 0)
        {
            list.Children.Add(new Border { Classes = { "menuCardDivider" }, Margin = new Thickness(6, 4) });
            var heading = new TextBlock
            {
                Text = "已打开的标签",
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
                Margin = new Thickness(10, 2, 10, 2),
            };
            heading.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgMetaBrush"));
            list.Children.Add(heading);
            foreach (var tab in tabs) list.Children.Add(CreateItem(tab));
        }

        Control CreateItem(MenuEntry item)
        {
            var (title, symbol, execute, submenu, selected, identity) = item;
            var icon = identity ?? DockChrome.Glyph(symbol, 16);
            icon.Classes.Add("menuCardIcon");
            var caption = new TextBlock
            {
                Text = title,
                MaxWidth = 235,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Classes = { "menuCardText" },
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(icon);
            Grid.SetColumn(caption, 1);
            row.Children.Add(caption);
            if (selected)
            {
                var check = DockChrome.Glyph(Icon.Checkmark, 16);
                check.Bind(FluentIcons.Avalonia.FluentIcon.ForegroundProperty, new DynamicResourceExtension("AccentBrush"));
                Grid.SetColumn(check, 2);
                row.Children.Add(check);
            }
            var button = new Button
            {
                Content = row,
                Classes = { "menuCardItem" },
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 0),
                MinWidth = submenu == null ? 168 : 0,
            };
            AutomationProperties.SetName(button, title);
            if (title.Length > 24) ToolTip.SetTip(button, title);
            button.Click += (_, _) =>
            {
                pane.CloseChooser();
                execute();
            };
            return submenu is { Length: > 0 } ? WithSubmenu(button, submenu.Select(CreateItem)) : button;
        }
        pane.ShowChooser(anchor, MenuCard(list));
    }

    private static PopupCard MenuCard(StackPanel list)
    {
        var card = new PopupCard
        {
            Margin = new Thickness(0),
            BoxShadow = default,
            Child = new ScrollViewer { Content = list, MaxHeight = 360 },
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return card;
    }

    private static Grid WithSubmenu(Button primary, IEnumerable<Control> entries)
    {
        var expand = WorkspaceHeaderTab.Tool(Icon.ChevronRight, Tr("dock.chooseShell"), 12);
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { primary, expand } };
        Grid.SetColumn(expand, 1);
        var options = new StackPanel { Spacing = 2 };
        var card = MenuCard(options);
        var popup = new Popup
        {
            PlacementTarget = line, Placement = PlacementMode.RightEdgeAlignedTop,
            ShouldUseOverlayLayer = false, WindowManagerAddShadowHint = false,
            Child = card, HorizontalOffset = 6, VerticalOffset = -6,
        };
        line.Children.Add(popup);
        foreach (var entry in entries) options.Children.Add(entry);

        // Leave time to cross the gap between the two native popup windows.
        var dismiss = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        dismiss.Tick += (_, _) =>
        {
            dismiss.Stop();
            if (!line.IsPointerOver && !card.IsPointerOver && !card.IsKeyboardFocusWithin) popup.IsOpen = false;
        };
        line.PointerEntered += (_, _) => { dismiss.Stop(); popup.IsOpen = true; };
        line.PointerExited += (_, _) => dismiss.Start();
        card.PointerEntered += (_, _) => dismiss.Stop();
        card.PointerExited += (_, _) => dismiss.Start();
        line.DetachedFromVisualTree += (_, _) => { dismiss.Stop(); popup.IsOpen = false; };
        void FocusOptions()
        {
            popup.IsOpen = true;
            options.Children[0].Focus();
        }
        expand.Click += (_, _) => FocusOptions();
        line.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Right) return;
            e.Handled = true;
            FocusOptions();
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Escape)) return;
            e.Handled = true;
            popup.IsOpen = false;
            primary.Focus();
        };
        return line;
    }

    private void OnTabDragMoved(string tabId, WorkspaceHeaderTabStrip strip, Point point)
    {
        var screen = strip.PointToScreen(point);
        var target = HitPane(screen);
        var zone = target is { } hit ? ResolveDrop(tabId, hit, screen) : null;
        if (target is not { } pane || zone is not { } destination || pane.IsHeaderPoint(screen))
        {
            ClearDropIndicator();
            return;
        }
        if (_dropPane != pane)
        {
            _dropPane?.HideDrop();
            _dropPane = pane;
        }
        pane.ShowDrop(destination);
    }

    private void ClearDropIndicator()
    {
        _dropPane?.HideDrop();
        _dropPane = null;
    }

    private void OnTabDragCancelled() => ClearDropIndicator();

    private void OnTabDragCompleted(string tabId, WorkspaceHeaderTabStrip strip, Point point)
    {
        OnTabDragCancelled();
        var screen = strip.PointToScreen(point);
        if (HitPane(screen) is { } hit)
        {
            if (ResolveDrop(tabId, hit, screen) is { } zone)
            {
                _tree.MoveTab(tabId, hit.PaneId, zone);
                _conversations.Select(tabId);
                Render();
                SaveLayout();
            }
            return;
        }

        TearOffAt(tabId, screen.X, screen.Y);
    }

    private DockDropZone? ResolveDrop(string tabId, AIDockPaneView target, PixelPoint screen)
    {
        if (_tree.FindLeafWithTab(tabId) is not { } source) return null;
        var zone = target.IsHeaderPoint(screen)
            ? DockDropZone.Center
            : DockDropOverlay.ZoneAt(target.Bounds.Size, target.PointToClient(screen));
        if (source.Id == target.PaneId && (zone == DockDropZone.Center || source.Tabs.Count == 1))
            return null;
        return zone;
    }

    private AIDockPaneView? HitPane(PixelPoint screen)
    {
        // Owned floating windows are above their owner when their bounds overlap.
        var paneIds = _tree.Floats.AsEnumerable().Reverse().SelectMany(item => Leaves(item.Tree))
            .Concat(Leaves(_tree.Root)).Select(leaf => leaf.Id);
        foreach (var id in paneIds)
        {
            if (!_panes.TryGetValue(id, out var pane) || !pane.IsEffectivelyVisible || pane.Bounds.Width <= 0 ||
                TopLevel.GetTopLevel(pane) == null) continue;
            try
            {
                if (new Rect(pane.Bounds.Size).Contains(pane.PointToClient(screen))) return pane;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { continue; }
        }
        return null;
    }

    private void TearOffAt(string tabId, double x, double y)
    {
        if (_tree.FindLeafWithTab(tabId) == null) return;
        _tree.TearOff(tabId, x, y);
        _conversations.Select(tabId);
        Render();
        SaveLayout();
    }

    private void OpenConversation(string? paneId)
    {
        if (_conversation.DockSessionID is { } sessionID) _conversations.Open(sessionID, paneId);
        else _tree.OpenTab(ConversationTabId, paneId);
        _activePaneId = _tree.FindLeafWithTab(ConversationTabId)?.Id;
        Render();
        SaveLayout();
    }

    private void CloseTab(string tabId) => _ = CloseTabAsync(tabId, confirm: true);
    private void ForceCloseTab(string tabId) => _ = CloseTabAsync(tabId, confirm: false);

    private async Task CloseTabAsync(string tabId, bool confirm)
    {
        try
        {
            if (_tree.FindLeafWithTab(tabId) is not { } leaf) return;
            var wasActive = leaf.Active == tabId;
            if (confirm && _tabs.TryGetValue(tabId, out var existing))
            {
                if (existing.View is AIWorkspaceDocument document && !await document.ConfirmCloseAsync()) return;
                if (existing.View is PluginDockTab plugin && !await plugin.ConfirmCloseAsync()) return;
            }
            if (_disposed) return;
            _conversations.Close(tabId);
            if (_tabs.Remove(tabId, out var tab)) tab.Dispose();
            _saved.Remove(tabId);
            _ephemeralPaths.Remove(tabId);
            Render();
            SaveLayout();
            if (wasActive && _panes.TryGetValue(leaf.Id, out var pane))
                Dispatcher.UIThread.Post(pane.FocusSelectedHeader, DispatcherPriority.Loaded);
        }
        catch (Exception error) { _logger.LogWarning(error, "Dock tab close failed for {TabId}", tabId); }
    }

    private void SyncFloats(IReadOnlyList<DockFloat> layouts)
    {
        foreach (var id in _floats.Keys.Except(layouts.Select(item => item.Id)).ToArray())
        {
            var closed = _floats[id];
            _floats.Remove(id);
            _floatLayouts.Remove(id);
            closed.Close();
        }

        // Wait until this dock is attached to a host window so floating windows always have an owner
        // and never pop up before the main window is shown or linger when minimized to tray.
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        foreach (var state in layouts)
        {
            if (_floats.ContainsKey(state.Id))
            {
                _floatLayouts[state.Id].SetLayout(state.Tree, RenderLeaf);
                continue;
            }
            var panel = new DockLayoutPanel();
            panel.SplitResized += OnSplitResized;
            panel.SplitResizeCompleted += SaveLayout;
            panel.SetLayout(state.Tree, RenderLeaf);
            var window = new Window
            {
                Title = owner.Title is { Length: > 0 } title ? title : "AI",
                Icon = Heron.ClientFramework.Shell.ShellBranding.WindowIcon,
                Width = state.Width,
                Height = state.Height,
                MinWidth = 360,
                MinHeight = 240,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = ClampFloatPosition(owner, state),
                Content = panel,
            };
            window.Bind(Window.BackgroundProperty, new DynamicResourceExtension("BgAppBrush"));
            var floatId = state.Id;
            window.PositionChanged += (_, _) =>
                _tree.UpdateFloatBounds(floatId, window.Position.X, window.Position.Y, window.Width, window.Height);
            window.Resized += (_, _) =>
                _tree.UpdateFloatBounds(floatId, window.Position.X, window.Position.Y, window.Width, window.Height);
            window.Closed += (_, _) => DockFloatBack(floatId);
            _floats[state.Id] = window;
            _floatLayouts[state.Id] = panel;
            window.Show(owner);
        }
    }

    private static PixelPoint ClampFloatPosition(Window owner, DockFloat state)
    {
        var rect = new PixelRect((int)state.X, (int)state.Y, Math.Max(360, (int)state.Width), Math.Max(240, (int)state.Height));
        foreach (var screen in owner.Screens.All)
        {
            var visible = rect.Intersect(screen.WorkingArea);
            if (visible.Width >= 48 && visible.Height >= 48) return rect.Position;
        }
        var area = (owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary)?.WorkingArea;
        if (area is not { Width: > 0, Height: > 0 } work) return rect.Position;
        var x = Math.Clamp(rect.X, work.X, Math.Max(work.X, work.Right - Math.Min(rect.Width, work.Width)));
        var y = Math.Clamp(rect.Y, work.Y, Math.Max(work.Y, work.Bottom - Math.Min(rect.Height, work.Height)));
        return new PixelPoint(x, y);
    }

    private void DockFloatBack(string floatId)
    {
        if (_disposed) return;
        var live = _tree.Floats.FirstOrDefault(item => item.Id == floatId);
        if (live == null) return;
        var tabIds = Leaves(live.Tree).SelectMany(leaf => leaf.Tabs).ToArray();
        _tree.Floats.RemoveAll(item => item.Id == floatId);
        _floats.Remove(floatId);
        if (_floatLayouts.Remove(floatId, out var layout)) layout.RemoveObsoletePanes(new HashSet<string>());
        foreach (var tabId in tabIds)
        {
            _tree.OpenTab(tabId);
            _conversations.Select(tabId);
        }
        Render();
        SaveLayout();
    }

    private void ApplyTabVisibility()
    {
        foreach (var leaf in _tree.AllLeaves())
        {
            if (!_panes.TryGetValue(leaf.Id, out var pane)) continue;
            pane.SetSurfacesVisible(TabsFor(leaf), leaf.Active);
        }
        var active = _tree.FindLeafWithTab(ConversationTabId)?.Active == ConversationTabId;
        // A collapsed parent skips layout, so WebView2 never creates its adapter on an empty startup.
        // Let the page initialize without painting the splash or intercepting input on another tab.
        _conversationContent.Opacity = active ? 1 : 0;
        _conversationContent.IsHitTestVisible = active;
        _conversationContent.IsVisible = active || (!_conversation.IsReady && !_conversation.HasLoadFailed);
        if (!active) _conversation.Browser.IsVisible = false;
    }

    private void RestoreLayout()
    {
        var raw = _runtime.LoadNativeDockLayout();
        if (raw == null) return;
        try
        {
            var snapshot = JsonSerializer.Deserialize(raw, LayoutJson.Default.LayoutSnapshot);
            if (snapshot?.Tree == null || !Leaves(snapshot.Tree).Any()) return;
            _tree.Root = snapshot.Tree;
            _tree.Floats.Clear();
            if (snapshot.Floats != null)
            {
                foreach (var item in snapshot.Floats)
                    if (item?.Tree != null && Leaves(item.Tree).Any()) _tree.Floats.Add(item);
            }
            _tree.Seed(snapshot.Seq);
            RestoreLegacyConversation(raw);
            var referenced = _tree.AllLeaves().SelectMany(leaf => leaf.Tabs).ToHashSet(StringComparer.Ordinal);
            foreach (var tab in snapshot.Tabs ?? [])
            {
                if (string.IsNullOrWhiteSpace(tab?.Id) || !referenced.Contains(tab.Id) || _tabs.ContainsKey(tab.Id)) continue;
                if (tab.Type == "plugin" && (tab.DocumentOwner != null || tab.Id.StartsWith("plugin:", StringComparison.Ordinal)))
                {
                    var view = new PluginDockTab(tab.DocumentOwner ?? tab.Id["plugin:".Length..], () => ForceCloseTab(tab.Id));
                    view.Refresh(null); // The plugin catalog can connect after layout restoration.
                    _tabs[tab.Id] = AIDockTab.Native(tab.Id, tab.Title, tab.Type, view);
                    _saved[tab.Id] = tab;
                    continue;
                }
                var request = new AIDockOpenRequest(tab.Type, tab.Title, tab.Path, tab.Url, tab.Id, tab.SessionId, tab.Line);
                var restored = _tabs[tab.Id] = CreateDockTab(request, tab.Type == "subagent" ? null : tab.SessionId, tab.Id, tab.Title,
                    tab.TerminalProfile, tab.TerminalDirectory);
                if (restored.View is AILocalTerminal terminal)
                {
                    _lastTerminalProfile ??= terminal.ProfileID;
                    _saved[tab.Id] = new SavedTab(tab.Id, terminal.TabTitle, tab.Type, null, null, null, null,
                        terminal.ProfileID, terminal.WorkingDirectory);
                }
                else
                {
                    _saved[tab.Id] = tab.Type == "subagent" ? tab with { SessionId = null } : tab;
                }
            }
            foreach (var missing in referenced.Where(id => !DockConversationTabs.IsConversation(id) && !_tabs.ContainsKey(id)).ToArray())
                _tree.CloseTab(missing);
            _conversations.Restore(snapshot.SelectedConversation);
            if (!Leaves(_tree.Root).Any())
                _tree.Root = new DockLeaf(ConversationTabId, [ConversationTabId], ConversationTabId);
        }
        catch (JsonException) { }
    }

    private void RestoreLegacyConversation(string raw)
    {
        // Early v1 layouts stored conversation as a pane flag rather than an ordinary tab ID.
        if (_tree.FindLeafWithTab(ConversationTabId) != null) return;
        using var json = JsonDocument.Parse(raw);
        var root = json.RootElement;
        if (root.TryGetProperty("tree", out var tree) && RestoreLegacyPane(tree)) return;
        if (root.TryGetProperty("floats", out var floats) && floats.ValueKind == JsonValueKind.Array)
            foreach (var window in floats.EnumerateArray())
                if (window.TryGetProperty("tree", out var pane) && RestoreLegacyPane(pane)) return;
    }

    private bool RestoreLegacyPane(JsonElement node)
    {
        if (node.TryGetProperty("conversation", out var pinned) && pinned.ValueKind == JsonValueKind.True &&
            node.TryGetProperty("id", out var id) && _tree.FindLeaf(id.GetString() ?? "") is { } leaf)
        {
            _tree.OpenTab(ConversationTabId, leaf.Id);
            _tree.Reorder(leaf.Id, ConversationTabId, 0);
            if (leaf.Active != null) _tree.Activate(leaf.Id, leaf.Active);
            return true;
        }

        return node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array &&
            children.EnumerateArray().Any(RestoreLegacyPane);
    }

    private void SaveLayout()
    {
        var snapshot = new LayoutSnapshot(_tree.Root, _tree.Floats.ToArray(), _saved.Values.ToArray(), _tree.Seq, ConversationTabId);
        var payload = JsonSerializer.SerializeToElement(snapshot, LayoutJson.Default.LayoutSnapshot);
        _runtime.SaveNativeDockLayout(payload);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SaveLayout();
        if (_pluginTabs != null) _pluginTabs.Changed -= OnPluginTabsChanged;
        _conversation.DockOpenRequested -= OnDockOpen;
        _conversation.DockCloseRequested -= OnConversationClose;
        _conversation.DockConversationRequested -= OnConversationRequested;
        _conversation.DockSessionChanged -= OnDockSessionChanged;
        _conversation.DockTabsChanged -= OnDockTabsChanged;
        _conversation.PresentationReady -= OnConversationReady;
        _conversation.DockSessionPresentationChanged -= OnConversationHeaderChanged;
        _conversation.LoadStateChanged -= OnConversationLoadStateChanged;
        foreach (var window in _floats.Values) window.Close();
        _floats.Clear();
        foreach (var view in _splitViews.Values) view.Dispose();
        _splitViews.Clear();
        foreach (var tab in _tabs.Values) tab.Dispose();
        _tabs.Clear();
        _factory.Dispose();
    }

    private IReadOnlyList<AIDockPaneTab> TabsFor(DockLeaf leaf) =>
        leaf.Tabs.Select(TabFor).Where(tab => tab != null).Cast<AIDockPaneTab>().ToArray();

    private AIDockPaneTab? TabFor(string tabId)
    {
        if (DockConversationTabs.IsConversation(tabId)) return ConversationHeader(tabId);

        if (!_tabs.TryGetValue(tabId, out var tab)) return null;
        if (tab.View is PluginDockTab plugin)
            return new AIDockPaneTab(tab.Id, plugin.Title ?? _saved[tab.Id].Title, plugin, tab.SetSurfaceVisible, plugin.Symbol, _saved[tab.Id].Path);
        var path = tab.Type == "editor" && _saved.TryGetValue(tabId, out var saved) ? saved.Path
            : _ephemeralPaths.GetValueOrDefault(tabId);
        if (tab.View is AILocalTerminal terminal)
        {
            return new AIDockPaneTab(tab.Id, terminal.TabTitle, tab.View, tab.SetSurfaceVisible, IconFor(tab.Type));
        }
        var icon = path == null ? IconFor(tab.Type) : DockChrome.FileIcon(path);
        return new AIDockPaneTab(tab.Id, tab.Title, tab.View, tab.SetSurfaceVisible, icon, path);
    }

    private static Icon IconFor(string type) => type switch
    {
        ConversationKind => Icon.Chat,
        "editor" => Icon.Folder,
        "git" => Icon.Branch,
        "terminal-bottom" => Icon.WindowNew,
        "subagent" => Icon.People,
        "codex-history" => Icon.Clock,
        "browser" => Icon.Globe,
        _ when type.StartsWith("editor:", StringComparison.Ordinal) => Icon.Document,
        _ => Icon.Document,
    };

    private IEnumerable<(string Type, string Title)> ChooserChoices()
    {
        yield return (ConversationKind, Tr("sidebar.newSession"));
        foreach (var choice in ToolChoices) yield return choice;
    }

    private static IEnumerable<DockLeaf> Leaves(DockNode node) => node switch
    {
        DockLeaf leaf => [leaf],
        DockSplit split => split.Children.SelectMany(Leaves),
        _ => [],
    };

    private sealed record SavedTab(string Id, string Title, string Type, string? Path, string? Url, string? SessionId, int? Line,
        string? TerminalProfile = null, string? TerminalDirectory = null, string? DocumentOwner = null);
    private sealed record LayoutSnapshot(DockNode? Tree, DockFloat[]? Floats, SavedTab[]? Tabs, int Seq, string? SelectedConversation = null);

    // Saving during plugin shutdown must not reflect over constructors in a live-edited controls assembly.
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(LayoutSnapshot))]
    private sealed partial class LayoutJson : JsonSerializerContext;
}

internal static class PanelExtensions
{
    public static void Detach(this Control control)
    {
        switch (control.Parent)
        {
            case Panel panel: panel.Children.Remove(control); break;
            case Decorator decorator when ReferenceEquals(decorator.Child, control): decorator.Child = null; break;
            case ContentControl content when ReferenceEquals(content.Content, control): content.Content = null; break;
        }
    }
}
