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
        _clock.Tick += (_, _) => Render();
        _clock.Start();
        Changed();
    }

    public void Detach()
    {
        runtime.WorkspacesChanged -= Changed;
        page.SidebarChanged -= Activity;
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

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["pinned"] = "已置顶会话", ["projects"] = "项目", ["ungrouped"] = "未分组", ["untitled"] = "新会话",
        ["noMatches"] = "没有匹配的会话", ["more"] = "还有更多结果", ["collapse"] = "收起",
        ["expand"] = "展开其余 {n} 个会话", ["leave"] = "查看其他会话"
    };

    private static string Age(long at)
    {
        var age = DateTimeOffset.Now - DateTimeOffset.FromUnixTimeMilliseconds(at);
        return age.TotalMinutes < 1 ? "刚刚" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}分钟"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours}小时" : $"{(int)age.TotalDays}天";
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
            new("group-by", "分组方式", "label"), Option("workspace", "工作区"), Option("workspace-tree", "工作区树"), Option("flat", "平铺"),
            new("order-by-separator", null, "separator"), new("order-by", "排序方式", "label"), Option("manual", "手动排序"), Option("updated", "最近更新"),
            new("archived-filter-separator", null, "separator"), new("filter-by", "筛选", "label"), Option("hide-archived", "隐藏已归档会话"),
            Option("show-archived", "显示已归档会话"), Option("only-archived", "仅显示已归档会话")];
        var toolbar = new AISidebarRow("heading", flat ? "会话" : "工作区", Searchable: true, ViewTitle: "视图选项",
            AddTitle: "添加工作区", Options: options, ConnectorsTitle: "连接器");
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
            if (c["parentSessionId"] != null || (blank && id != _selected) || (filter != "show-archived" && archived != hidden)) continue;
            var at = c["updated"]!.GetValue<long>();
            var activity = _activity.GetValueOrDefault(id);
            var status = hidden ? null : c["active"] != null && activity?.Status != "warning" ? "ongoing" : activity?.Status;
            var row = new AISidebarRow("session", blank || title.Length == 0 ? "新会话" : title, id,
                providers.GetValueOrDefault(Field(c, "model")) ?? activity?.Icon, blank ? "" : Age(at), id == _selected, hidden,
                Pinned: pinned, PinTitle: hidden || blank ? null : pinned ? "取消置顶" : "置顶",
                ArchiveTitle: blank ? null : hidden ? "取消归档" : "归档", MoreTitle: blank ? null : "更多",
                Renamable: !blank, Draggable: !blank && !hidden, Status: status,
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
            var row = new AISidebarRow("workspace", name, id, icon, Pinned: Pinned(space), CreateTitle: "新会话",
                PinTitle: Preset(space) ? null : Pinned(space) ? "取消置顶工作区" : "置顶工作区",
                IconTitle: "工作区设置", Draggable: true, Account: parents.GetValueOrDefault(id), HoverPath: path);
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
        var labels = new Dictionary<string,string>(Labels) { ["empty"] = archived ? "暂无已归档的会话" : "暂无会话" };
        _sidebar.ApplyCatalog(JsonSerializer.SerializeToElement(new { flat, archived, toolbar, sessions, folders, parents, cards, labels,
            selectedAgent = _selectedAgent, limit = 100, limits = view?["limits"] }, Json));
    }
}
