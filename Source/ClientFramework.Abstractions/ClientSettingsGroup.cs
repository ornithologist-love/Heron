using Avalonia.Controls;

namespace Heron.ClientFramework.Abstractions;

/// <summary>Export one group per plugin. Pages are shown in declaration order.</summary>
public sealed record ClientSettingsGroup(string Title, IReadOnlyList<ClientSettingsPage> Pages, int Order = 0);

public sealed record ClientSettingsPage(string Id, string Title, Func<ClientSettingsContent> Create, bool SelfScrolling = false);

public sealed record ClientSettingsContent(Control Body, Control? Actions = null, Func<ValueTask>? Release = null);
