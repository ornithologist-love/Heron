using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace HeronAI.Sidebar;

public sealed partial class SidebarCommands
{
    private AISidebar? _sidebar;
    private ILogger? _logger;
    private readonly CancellationTokenSource _stop = new();
    private bool _loading, _dirty;
    private JsonNode? _snapshot;
    private string? _selected;
    private string? _selectedAgent;
    private readonly Dictionary<string, AISidebarRow> _activity = [];
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Field(JsonNode? n, string field) => n?[field]?.ToString() ?? "";
    private static bool Flag(JsonNode? n, string field) => n?[field]?.GetValue<bool>() == true;
    private static string[] Order(JsonNode? layout, string field) =>
        layout?[field]?.AsArray().Select(x => x!.ToString()).ToArray() ?? [];

    public void Attach(AISidebar sidebar, ILogger logger)
    {
        _sidebar = sidebar;
        _logger = logger;
        runtime.WorkspacesChanged += Changed;
        page.SidebarChanged += Activity;
        page.PickSidebarIcon = PickIconAsync;
        _clock.Tick += (_, _) => Render();
        _clock.Start();
        Changed();
    }

    public void Detach()
    {
        runtime.WorkspacesChanged -= Changed;
        page.SidebarChanged -= Activity;
        page.PickSidebarIcon = null;
        _clock.Stop();
        _stop.Cancel();
    }

    private async Task RememberSelection(string id)
    {
        if (_selected == id) return;
        _selected = id;
        try { await runtime.WorkspaceActionAsync("selection", new { id }, _stop.Token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { _logger?.LogWarning("Selection save failed: {Error}", e.GetType().Name); }
    }

    private void Activity(JsonElement canvas)
    {
        // The canvas owns selection, unread and pending interaction indicators.

        _activity.Clear();
        _selectedAgent = canvas.TryGetProperty("selectedAgent", out var child) ? child.GetString() : null;
        foreach (var item in canvas.GetProperty("sessions").EnumerateArray())
        {
            var row = item.GetProperty("row").Deserialize<AISidebarRow>(Json)!;
            _activity[row.Id!] = row;
            if (row.Selected) _ = RememberSelection(row.Id!);
        }
        Changed();
    }

    private void Changed() => Dispatcher.UIThread.Post(Reload);

    private async void Reload()
    {
        if (_stop.IsCancellationRequested) return;
        _dirty = true;
        if (_loading) return;
        _loading = true;
        try
        {
            while (_dirty && !_stop.IsCancellationRequested)
            {
                _dirty = false;
                _snapshot = await runtime.ReadWorkspaceAsync(_stop.Token);
                if (!_dirty && !_stop.IsCancellationRequested) Render();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { _logger?.LogWarning("Workspace refresh failed: {Error}", e.GetType().Name); }
        finally { _loading = false; }
    }

    private static string Age(long at)
    {
        var age = DateTimeOffset.Now - DateTimeOffset.FromUnixTimeMilliseconds(at);
        return age.TotalMinutes < 1 ? Tr("sidebar.justNow") : age.TotalHours < 1 ? Tr("sidebar.ageMinutes", (int)age.TotalMinutes)
            : age.TotalDays < 1 ? Tr("sidebar.ageHours", (int)age.TotalHours) : Tr("sidebar.ageDays", (int)age.TotalDays);
    }

    private void Render()
    {
        if (_snapshot is not { } data || _sidebar == null) return;
        var layout = data["layout"];
        var view = layout?["nativeView"];
        _selected ??= view?["selected"]?.ToString();
        var group = view?["group"]?.ToString() ?? "workspace";
        var sort = view?["sort"]?.ToString() ?? "updated";
        var filter = view?["filter"]?.ToString() ?? "hide-archived";
        bool archived = filter == "only-archived", flat = group == "flat";
        AIViewOption Option(string id, string label) => new(id, label, Selected: id == group || id == sort || id == filter);
        AIViewOption[] options = [
            new("group-by", Tr("sidebar.groupBy"), "label"), Option("workspace", Tr("sidebar.workspace")), Option("workspace-tree", Tr("sidebar.workspaceTree")), Option("flat", Tr("sidebar.flat")),
            new("order-by-separator", null, "separator"), new("order-by", Tr("sidebar.sortBy"), "label"), Option("manual", Tr("sidebar.manualOrder")), Option("updated", Tr("sidebar.lastUpdated")),
            new("archived-filter-separator", null, "separator"), new("filter-by", Tr("sidebar.filter"), "label"), Option("hide-archived", Tr("sidebar.hideArchived")),
            Option("show-archived", Tr("sidebar.showArchived")), Option("only-archived", Tr("sidebar.onlyArchived"))];
        if (data["codexHistory"]?.GetValue<bool>() == true)
            options = [.. options, new("codex-separator", null, "separator"), Option("codex-history", Tr("sidebar.codexHistory"))];
        var toolbar = new AISidebarRow("heading", flat ? Tr("sidebar.sessions") : Tr("sidebar.workspace"), Searchable: true, ViewTitle: Tr("sidebar.viewOptions"),
            AddTitle: Tr("sidebar.addWorkspace"), Options: options, ConnectorsTitle: Tr("sidebar.connectors"));
        var fleets = data["fleets"]?.Deserialize<SidebarFleet[]>(Json);
        var grouped = fleets?.SelectMany(g => g.Members.Append(g.Leader)).ToHashSet() ?? [];
        var pins = Order(layout, "pins");
        var spaces = data["workspaces"]!.AsArray().OfType<JsonNode>()
            .Where(w => Field(w, "id") != "default").ToArray();
        var providers = data["models"]!.AsArray().OfType<JsonNode>().ToDictionary(m => Field(m,"id"), m => Field(m,"provider"));
        var rows = new List<AISidebarRow>();
        var sessions = new List<object>();
        var paths = new Dictionary<string, string>();
        var cards = new List<object>();
        var folders = new List<object>();
        var parents = new Dictionary<string, string>();
        static int Index(string[] ids, string id) { var pos = Array.IndexOf(ids, id); return pos < 0 ? int.MaxValue : pos; }
        var flatOrder = Order(layout, "order.flat");
        foreach (var c in data["chats"]!.AsArray().OfType<JsonNode>()
            .OrderBy(c => flat && sort == "manual" ? Index(flatOrder, Field(c,"id")) : 0))
        {
            string id = Field(c,"id"), path = Field(c,"workspace"), title = Field(c,"title");
            bool blank = Flag(c,"blank"), hidden = Flag(c,"archived"), pinned = !hidden && pins.Contains(id);
            if (c["parentSessionId"] != null || (blank && id != _selected && !grouped.Contains(id)) || (filter != "show-archived" && archived != hidden)) continue;
            var at = c["updated"]!.GetValue<long>();
            var activity = _activity.GetValueOrDefault(id);
            var status = hidden ? null : c["active"] != null && activity?.Status != "warning" ? "ongoing" : activity?.Status;
            var row = new AISidebarRow("session", (blank && !grouped.Contains(id)) || title.Length == 0 ? Tr("sidebar.newSession") : title, id,
                providers.GetValueOrDefault(Field(c, "model")) ?? activity?.Icon, blank ? "" : Age(at), id == _selected, hidden,
                Pinned: pinned, PinTitle: hidden || blank ? null : pinned ? Tr("sidebar.unpin") : Tr("sidebar.pin"),
                ArchiveTitle: blank ? null : hidden ? Tr("sidebar.unarchive") : Tr("sidebar.archive"), MoreTitle: blank ? null : Tr("sidebar.more"),
                Renamable: !blank, Draggable: !hidden && !Flag(c, "dshHistory") && (!blank || fleets != null), Status: status,
                StatusTitle: activity?.StatusTitle, HoverPath: path, HoverTime: activity?.HoverTime, HoverState: activity?.HoverState);
            rows.Add(row);
            paths[id] = path;
            sessions.Add(new { row, blank, title, updatedAt = at, workspace = Path.GetFileName(path),
                attention = row.Running || row.Waiting || row.Done, agents = c["subagentCatalog"] });
        }
        JsonNode? Own(string id) => data["decorations"]?["decorations"]?["local:" + id];
        bool Preset(JsonNode space) => Field(space, "source") is not ("" or "$local");
        bool Pinned(JsonNode space) => Preset(space) || Flag(Own(Field(space,"id")), "pinned");
        var order = Order(layout, "workspaces");
        foreach (var space in spaces.OrderByDescending(Pinned).ThenBy(w => Index(order, Field(w,"id"))))
        {
            string id = Field(space,"id"), path = Field(space,"path"), name = Field(space,"name");
            var members = rows.Where(row => paths[row.Id!] == path).Select(row => row.Id!).ToArray();
            if (archived && members.Length == 0) continue;
            if (sort == "manual")
            {
                var manual = Order(layout, "order." + id);
                members = members.OrderBy(x => Index(manual, x)).ToArray();
            }
            if (group == "workspace-tree")
            {
                var parent = spaces.Where(p => path.Length > Field(p,"path").Length && path.StartsWith(Path.TrimEndingDirectorySeparator(Field(p,"path")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    .MaxBy(p => Field(p,"path").Length);
                if (parent != null && parent != space) parents[id] = Field(parent,"id");
            }
            var icon = Own(id)?["icon"]?["src"]?.ToString() ?? sourceIcon?.Invoke(Field(space, "source"));
            var row = new AISidebarRow("workspace", name, id, icon, Pinned: Pinned(space), CreateTitle: Tr("sidebar.newSession"),
                PinTitle: Preset(space) ? null : Pinned(space) ? Tr("sidebar.unpinWorkspace") : Tr("sidebar.pinWorkspace"),
                IconTitle: Tr("sidebar.workspaceSettings"), Draggable: true, Account: parents.GetValueOrDefault(id), HoverPath: path);
            folders.Add(new { row, members, expanded = view?["expanded"]?[id]?.GetValue<bool>() });
        }
        var loose = rows.Where(row => !spaces.Any(w => Field(w,"path") == paths[row.Id!])).Select(row => row.Id!).ToArray();
        if (loose.Length > 0) folders.Add(new { row = new AISidebarRow("workspace", "", ""), members = loose, recent = true });
        if (!flat && !archived)
            foreach (var id in pins)
                if (rows.Find(r => r.Id == id) is { } item)
                {
                    var owner = spaces.FirstOrDefault(w => Field(w, "path") == paths[id]);
                    cards.Add(new { id, title = item.Title, workspace = Field(owner, "name") });
                }
        var labels = new Dictionary<string, string>
        {
            ["pinned"] = Tr("sidebar.pinnedSessions"), ["projects"] = Tr("sidebar.projects"), ["ungrouped"] = Tr("sidebar.ungrouped"),
            ["untitled"] = Tr("sidebar.newSession"), ["noMatches"] = Tr("sidebar.noMatches"), ["more"] = Tr("sidebar.moreResults"),
            ["collapse"] = Tr("sidebar.collapse"), ["expand"] = Tr("sidebar.expandRemaining", "{n}"),
            ["leave"] = Tr("sidebar.viewOtherSessions"), ["empty"] = archived ? Tr("sidebar.noArchivedSessions") : Tr("sidebar.noSessions")
        };
        _sidebar.ApplyCatalog(JsonSerializer.SerializeToElement(new { flat, archived, toolbar, sessions, folders, parents, cards, labels, fleets,
            selectedAgent = _selectedAgent, limit = 100, limits = view?["limits"] }, Json));
    }
}
