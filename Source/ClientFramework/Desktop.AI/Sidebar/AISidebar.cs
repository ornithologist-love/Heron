using System.Collections.ObjectModel;
using Heron.ClientFramework.Shell;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace HeronAI.Sidebar;

public sealed record AIViewOption(string Id, string? Label, string? Type = null, bool Selected = false)
    : SidebarOption(Id, Label, Type, Selected);

// Rows projected by the native sidebar from the shared workspace catalog.
public record AISidebarRow(string Kind, string Title, string? Id = null, string? Icon = null,
    string? Time = null, bool Selected = false, bool Archived = false, bool Nested = false,
    bool Pinned = false, bool Expanded = false, string? Detail = null, bool Searchable = false,
    string? ViewTitle = null, string? AddTitle = null, AIViewOption[]? Options = null,
    int Depth = 0, string? CreateTitle = null,
    string? PinTitle = null, string? ArchiveTitle = null, string? MoreTitle = null, string? IconTitle = null,
    bool Renamable = false, bool Draggable = false, string? Account = null,
    string? Status = null, string? StatusTitle = null, string? Snippet = null, bool SearchResult = false, bool Reveal = false,
    string? HoverPath = null, string? HoverTime = null, string? HoverState = null,
    string? ConnectorsTitle = null, bool ConnectorsActive = false, string? WorkspaceIcon = null) : ISidebarItem
{
    public bool Running => !Archived && Status == "ongoing";
    public bool Waiting => !Archived && Status == "warning";
    public bool Done => !Archived && Status == "done";
    public bool Scheduled => !Archived && Status == "scheduled";
    public bool HasStatus => Running || Waiting || Done || Scheduled;
    public bool ReserveStatus => Kind == "session" && (Nested || SearchResult || HasStatus);
    public bool HasSnippet => !string.IsNullOrEmpty(Snippet);
    public bool IsCard => Kind == "session" && Pinned && !Nested && HasDetail;
    public bool IsWorkspace => Kind == "workspace";
    public string? FleetID { get; init; }
    public string? FleetColor { get; init; }
    bool ISidebarItem.IsGroup => Kind == "fleet";
    internal IBrush? FleetBrush => FleetColor is { Length: 7 } hex && Color.TryParse(hex, out var color)
        ? new ImmutableSolidColorBrush(color) : null;
    IBrush? ISidebarItem.BranchBrush => Nested && FleetID != null ? FleetBrush ?? Brushes.Gray : null;
    public int AgentCount { get; init; }
    public bool HasAgents => AgentCount > 0;
    public string AgentToggleTitle => Kind == "fleet"
        ? Expanded ? Tr("fleet.collapse", AgentCount) : Tr("fleet.expand", AgentCount)
        : Expanded ? Tr("sidebar.collapseSubsessions", AgentCount) : Tr("sidebar.expandSubsessions", AgentCount);
    int ISidebarItem.ChildCount => AgentCount;
    string ISidebarItem.ToggleTitle => AgentToggleTitle;
    string? ISidebarItem.ActionTitle => ConnectorsTitle;
    bool ISidebarItem.ActionActive => ConnectorsActive;
    IReadOnlyList<SidebarOption>? ISidebarItem.ViewOptions => Options;
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public bool IsEntry => Kind is "workspace" or "session" or "fleet";
    public bool IsEmpty => Kind == "empty";
    public bool IsOverflow => Kind == "overflow";
    public bool LeaveArchived => Kind == "leave-archived";
    public bool IsHeading => Kind == "heading";
}

public sealed record AISidebarAgentRow(string Title, string? Id, string ParentSessionID, bool HasNextAgent)
    : AISidebarRow("subagent", Title, Id), ISidebarChild
{
    bool ISidebarChild.HasNext => HasNextAgent;
    public bool Failed => Status == "failed";
}

public sealed partial class AISidebar(Func<AISidebarRow, Task> activate, Func<AISidebarRow, Control?> icon,
    Func<string, object?, Task<System.Text.Json.JsonElement>> request) : ISidebarSource
{
    IEnumerable<ISidebarItem> ISidebarSource.Items => Rows;
    public Task<System.Text.Json.JsonElement> RequestAsync(string action, object? value) => request(action, value);
    public ObservableCollection<AISidebarRow> Rows { get; } = [];
    public async Task ActivateAsync(AISidebarRow row)
    {
        if (row.IsWorkspace && row.Expanded) Collapse(row.Id!);
        if (row.SearchResult && !row.Archived) _reveal = row.Id;
        try { await activate(row); }
        catch { _reveal = null; throw; }
    }
    public Control? CreateIcon(AISidebarRow row) => icon(row);

    public event Action<int>? RevealRequested;

    public void Update(IReadOnlyList<AISidebarRow> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == Rows.Count) Rows.Add(rows[i]);
            else if (Rows[i] != rows[i])
            {
                // The same view choices arrive as a fresh JSON array on every clock tick.
                var old = Rows[i];
                if (old.Options != null && rows[i].Options is { } options &&
                    old.Options.SequenceEqual(options) && old with { Options = options } == rows[i]) continue;
                Rows[i] = rows[i];
            }
        }
        while (Rows.Count > rows.Count) Rows.RemoveAt(Rows.Count - 1);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Reveal) RevealRequested?.Invoke(i);
    }
}
