using Avalonia.Controls;

namespace Heron.ClientFramework.Abstractions;

/// <summary>Optional workspace contribution. Export one factory per plugin, independent of its sidebar page.</summary>
public sealed record ClientPluginTab(string Title, string Icon, Func<Action, ClientPluginTabView> Create);

/// <summary>A fresh view per open. The host checks confirmation only for user-initiated closes.</summary>
public sealed record ClientPluginTabView(Control View, Func<Task<bool>>? ConfirmCloseAsync = null);

/// <summary>One menu entry, with a fresh dock slot for each untitled or distinct local document.</summary>
public sealed record ClientPluginDocuments(string Title, string Icon, Func<ClientDocumentContext, ClientPluginTabView> Create);

/// <summary>UI-thread callbacks scoped to a single view. A null path requests a new untitled document.</summary>
public sealed record ClientDocumentContext(
    string? InitialPath,
    Action<string?> Open,
    Func<string, bool> IsOpenElsewhere,
    Action<string?, string, string?> Update,
    Action Close);

public interface IClientTabCatalog
{
    event Action? Changed;
    IReadOnlyList<(string Owner, ClientPluginTab Tab)> Tabs { get; }
    IReadOnlyList<(string Owner, ClientPluginDocuments Documents)> Documents => [];
}
