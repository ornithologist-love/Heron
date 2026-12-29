using Avalonia.Controls;

namespace Heron.ClientFramework.Abstractions;

/// <summary>Optional workspace contribution. Export one factory per plugin, independent of its sidebar page.</summary>
public sealed record ClientPluginTab(string Title, string Icon, Func<Action, ClientPluginTabView> Create);

/// <summary>A fresh view per open. The host checks confirmation only for user-initiated closes.</summary>
public sealed record ClientPluginTabView(Control View, Func<Task<bool>>? ConfirmCloseAsync = null);

public interface IClientTabCatalog
{
    event Action? Changed;
    IReadOnlyList<(string Owner, ClientPluginTab Tab)> Tabs { get; }
}
