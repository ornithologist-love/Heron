using System.Text.Json;

namespace HeronAI.Sidebar;

// The canvas supplies the ordered session catalog and allowed actions. Avalonia owns the visible list.
internal sealed record SidebarAgent(string Id, string Label, bool Running, string? Status, string? Operation,
    string? Task, int? Round, int? Rounds);
internal sealed record SidebarSession(AISidebarRow Row, bool Blank, string Title, long UpdatedAt, string Workspace,
    bool Attention, SidebarAgent[]? Agents = null);
internal sealed record SidebarFolder(AISidebarRow Row, bool Recent, bool? Expanded, string[] Members);
internal sealed record SidebarCard(string Id, string Title, string Workspace);
internal sealed record SidebarFleet(string Id, string Name, string Leader, string[] Members,
    string? Color = null, string? Icon = null);
internal sealed record SidebarCatalog(bool Hidden, bool Flat, bool Archived, int Limit, AISidebarRow Toolbar,
    SidebarSession[] Sessions, SidebarFolder[] Folders, SidebarCard[] Cards, Dictionary<string, string> Parents,
    Dictionary<string, string> Labels, Dictionary<string, int>? Limits = null, string? SelectedAgent = null, SidebarFleet[]? Fleets = null);

public sealed partial class AISidebar
{
    private static readonly JsonSerializerOptions CatalogJson = new(JsonSerializerDefaults.Web);
    private const int PageSize = 5;
    private const int AttentionLimit = 50;
    private readonly Dictionary<string, int> _limits = [];
    private readonly Dictionary<string, int> _next = [];
    private readonly Dictionary<string, bool> _agentExpansion = [];
    private SidebarCatalog? _catalog;
    private string _query = "";
    private string? _reveal;

    public void ApplyCatalog(JsonElement value)
    {
        var lastAgent = _catalog?.SelectedAgent;
        _catalog = value.Deserialize<SidebarCatalog>(CatalogJson)!;
        if (_catalog.SelectedAgent is { } active && lastAgent != active &&
            _catalog.Sessions.FirstOrDefault(s => s.Agents?.Any(a => a.Id == active) == true)?.Row.Id is { } parent)
            _agentExpansion.Remove(parent);
        if (_catalog.Limits != null)
            foreach (var pair in _catalog.Limits) _limits.TryAdd(pair.Key, pair.Value);
        RefreshRows();
    }

    public void ToggleAgents(AISidebarRow row)
    {
        if (!row.HasAgents || row.Id == null) return;
        _agentExpansion[row.Kind == "fleet" ? row.FleetID! : row.Id] = !row.Expanded;
        RefreshRows();
    }

    public void Search(string text)
    {
        text = text.Replace("\0", "");
        if (text.Length > 500) text = text[..(char.IsSurrogatePair(text, 499) ? 499 : 500)];
        _query = text.Trim();
        RefreshRows();
    }

    public async Task ExpandAsync(string id)
    {
        if (!_next.TryGetValue(id, out var limit)) return;
        Expand(id);
        await RequestAsync("sidebar-limit", new { id, limit });
    }

    public void Expand(string id)
    {
        if (!_next.TryGetValue(id, out var limit)) return;
        _limits[id] = limit;
        RefreshRows();
    }

    private void Collapse(string id)
    {
        if (_catalog == null) return;
        foreach (var folder in _limits.Keys.ToArray())
        {
            for (string? key = folder; key != null; key = _catalog.Parents.GetValueOrDefault(key))
                if (key == id) { _limits.Remove(folder); break; }
        }
    }

    private void RefreshRows()
    {
        if (_catalog is not { } c) return;
        if (c.Hidden) { Update([]); return; }
        if (_query.Length != 0) { Update(SearchRows(c)); return; }

        _next.Clear();
        var rows = new List<AISidebarRow>();
        var labels = c.Labels;
        var sessions = c.Sessions.ToDictionary(s => s.Row.Id!);
        var pinned = new HashSet<string>();
        AISidebarRow Select(AISidebarRow row) => row with { Reveal = row.Id == _reveal };
        if (!c.Archived && c.Fleets is { } fleets)
        {
            rows.Add(new("heading", fleets.Length == 0 ? "Fleet" : $"Fleet  {fleets.Length}", CreateTitle: Tr("fleet.create")));
            foreach (var group in fleets)
            {
                if (!sessions.TryGetValue(group.Leader, out var lead)) continue;
                pinned.Add(group.Leader);
                pinned.UnionWith(group.Members);
                var expanded = _agentExpansion.GetValueOrDefault(group.Id, true) || group.Members.Contains(_reveal);
                rows.Add(Select(lead.Row) with
                {
                    Kind = "fleet", FleetID = group.Id, Title = group.Name, AgentCount = group.Members.Length,
                    Icon = group.Icon, FleetColor = group.Color,
                    Expanded = expanded, PinTitle = null, Pinned = false, ArchiveTitle = null, Draggable = false,
                    Renamable = false, Time = null, CreateTitle = Tr("fleet.add"),
                    MoreTitle = Tr("fleet.manage"), HoverPath = lead.Row.Title + " · " + lead.Row.HoverPath
                });
                if (!expanded) continue;
                foreach (var member in group.Members)
                    if (sessions.TryGetValue(member, out var child))
                        rows.Add(Select(child.Row) with
                        {
                            FleetID = group.Id, FleetColor = group.Color, Depth = 1, Nested = true, PinTitle = null, Pinned = false,
                            MoreTitle = child.Row.MoreTitle ?? Tr("fleet.manage"), ArchiveTitle = null
                        });
            }
        }
        rows.Add(c.Toolbar);
        if (c.Flat)
            rows.AddRange(c.Sessions.Where(s => !pinned.Contains(s.Row.Id!)).Select(s => Select(s.Row)));
        else
        {
            if (c.Cards.Any(card => !pinned.Contains(card.Id)))
            {
                rows.Add(new("heading", labels["pinned"]));
                foreach (var card in c.Cards)
                    if (!pinned.Contains(card.Id) && sessions.TryGetValue(card.Id, out var item))
                    {
                        pinned.Add(card.Id);
                        var owner = c.Folders.FirstOrDefault(g => !g.Recent && g.Members.Contains(card.Id));
                        rows.Add(Select(item.Row) with { Title = card.Title, Detail = card.Workspace,
                            WorkspaceIcon = owner?.Row.Icon, Pinned = true });
                    }
                rows.Add(new("heading", labels["projects"]));
            }
            var rendered = c.Folders.Select(g => g.Row.Id!).ToHashSet();
            string? Parent(SidebarFolder folder)
            {
                var key = folder.Row.Account;
                while (key != null && !rendered.Contains(key)) key = c.Parents.GetValueOrDefault(key);
                return key;
            }
            // The empty string is the ungrouped account, so only null denotes the root.
            var children = c.Folders.ToLookup(Parent);
            var selected = c.Sessions.FirstOrDefault(s => s.Row.Selected)?.Row.Id;
            var ancestors = c.Parents.Values.ToHashSet();
            void AddFolders(string? parent, int depth)
            {
                foreach (var folder in children[parent])
                {
                    var id = folder.Row.Id!;
                    if (folder.Recent && folder.Row.Title.Length == 0)
                    {
                        foreach (var key in folder.Members)
                            if (!pinned.Contains(key) && sessions.TryGetValue(key, out var loose)) rows.Add(Select(loose.Row));
                        continue;
                    }
                    var expanded = folder.Recent || (folder.Expanded ??
                        (ancestors.Contains(id) || (selected != null && folder.Members.Contains(selected))));
                    rows.Add(folder.Recent ? new("heading", folder.Row.Title) : folder.Row with { Depth = depth, Expanded = expanded });
                    if (!expanded) continue;
                    AddFolders(id, depth + 1);
                    var members = folder.Members.Where(key => !pinned.Contains(key) && sessions.ContainsKey(key))
                        .Select(key => sessions[key]).ToArray();
                    var baseline = PageSize;
                    var total = 0;
                    foreach (var member in members)
                    {
                        if (member.Blank) continue;
                        total++;
                        if (total <= AttentionLimit && (member.Attention || member.Row.Selected))
                            baseline = Math.Max(baseline, total);
                        if (member.Row.Id == _reveal) _limits[id] = Math.Max(total, _limits.GetValueOrDefault(id));
                    }
                    var mark = Math.Max(baseline, _limits.GetValueOrDefault(id));
                    var count = 0;
                    foreach (var member in members)
                        if (member.Blank || ++count <= mark)
                            rows.Add(Select(member.Row) with { Account = id, Nested = true, Depth = depth });
                    if (total <= baseline) continue;
                    var remaining = Math.Max(0, total - mark);
                    _next[id] = remaining == 0 ? 0 : remaining <= PageSize ? int.MaxValue : mark + PageSize;
                    rows.Add(new("overflow", remaining == 0 ? labels["collapse"] :
                        labels["expand"].Replace("{n}", remaining.ToString()), id, Nested: true, Depth: depth));
                }
            }
            AddFolders(null, 0);
        }
        if (c.Flat ? c.Sessions.Length == 0 : c.Folders.Length == 0)
        {
            rows.Add(new("empty", labels["empty"], Archived: c.Archived));
            if (c.Archived) rows.Add(new("leave-archived", labels["leave"]));
        }
        if (rows.Any(row => row.Reveal)) _reveal = null;
        // Only top-level sessions participate in ordering, paging, search and pinning.
        var tree = new List<AISidebarRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Kind != "session" || row.Archived || row.Id == null ||
                sessions[row.Id].Agents is not { Length: > 0 } agents)
            {
                tree.Add(row);
                continue;
            }
            var selected = agents.Any(a => a.Id == c.SelectedAgent);
            var expanded = _agentExpansion.GetValueOrDefault(row.Id, selected || row.Selected || agents.Any(a => a.Running));
            tree.Add(row with { AgentCount = agents.Length, Expanded = expanded, Selected = row.Selected && !(expanded && selected) });
            if (!expanded) continue;
            for (var i = 0; i < agents.Length; i++)
            {
                var agent = agents[i];
                var (state, hint) = agent.Status switch
                {
                    "failed" => ("failed", Tr("sidebar.failed")),
                    "interrupted" => ("scheduled", Tr("sidebar.interrupted")),
                    "waiting" => ("warning", Tr("sidebar.waiting")),
                    _ when agent.Running => ("ongoing", Tr("sidebar.running")),
                    _ => ("done", Tr("sidebar.completed"))
                };
                var mode = agent.Operation == "GroupChat" ? Tr("sidebar.groupChatRound", agent.Round, agent.Rounds) : agent.Operation;
                var label = string.IsNullOrEmpty(agent.Task) ? agent.Label : $"{agent.Label} · {agent.Task}";
                tree.Add(new AISidebarAgentRow(label, agent.Id, row.Id, i + 1 < agents.Length)
                {
                    Selected = agent.Id == c.SelectedAgent,
                    Depth = row.Depth + (row.ReserveStatus ? 2 : 1), Status = state, StatusTitle = hint,
                    Time = agent.Rounds > 1 ? $"{agent.Round}/{agent.Rounds}" : null,
                    HoverTime = string.IsNullOrEmpty(mode) ? hint : $"{mode} · {hint}"
                });
            }
        }
        Update(tree);
    }

    private List<AISidebarRow> SearchRows(SidebarCatalog catalog)
    {
        var result = new List<AISidebarRow>();
        var names = new Dictionary<string, string>();
        foreach (var folder in catalog.Folders.Where(f => f.Row.Id != ""))
            foreach (var id in folder.Members) names.TryAdd(id, folder.Row.Title);
        bool Match(string value) => value.Contains(_query, StringComparison.OrdinalIgnoreCase);
        var snippets = 0;
        foreach (var fleet in catalog.Fleets ?? [])
            if (Match(fleet.Name) && catalog.Sessions.FirstOrDefault(s => s.Row.Id == fleet.Leader) is { } lead)
                result.Add(new("fleet", fleet.Name, fleet.Leader, Icon: fleet.Icon, Detail: lead.Row.Title, SearchResult: true)
                    { FleetID = fleet.Id, FleetColor = fleet.Color });
        foreach (var session in catalog.Sessions.Where(s => !s.Blank)
            .OrderByDescending(s => s.UpdatedAt).ThenBy(s => s.Row.Id, StringComparer.Ordinal))
        {
            var row = session.Row;
            var name = names.GetValueOrDefault(row.Id!, session.Workspace);
            var titleMatch = Match(session.Title);
            if (!titleMatch && !Match(name) && !Match(row.Id!)) continue;
            if (result.Count == catalog.Limit) { result.Add(new("heading", catalog.Labels["more"])); break; }
            result.Add(new("session", session.Title.Length > 0 ? session.Title : catalog.Labels["untitled"], row.Id, row.Icon,
                Selected: row.Selected, Archived: row.Archived, SearchResult: true, Status: row.Status,
                StatusTitle: row.StatusTitle, ArchiveTitle: row.Archived ? row.ArchiveTitle : null,
                Detail: name.Length == 0 ? catalog.Labels["ungrouped"] : name,
                Snippet: titleMatch && ++snippets <= 20 ? session.Title : null));
        }
        if (result.Count == 0) result.Add(new("heading", catalog.Labels["noMatches"]));
        else if (snippets > 20 && result[^1].Kind != "heading") result.Add(new("heading", catalog.Labels["more"]));
        return result;
    }
}
