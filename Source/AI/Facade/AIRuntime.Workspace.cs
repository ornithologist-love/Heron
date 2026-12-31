using System.Text.Json;
using System.Text.Json.Nodes;

namespace HeronAI.Facade;

public sealed partial class AIRuntime
{
    private readonly SemaphoreSlim _sidebarWrite = new(1);

    public Task<JsonNode> ReadHistoryThreadsAsync(string source, CancellationToken token) =>
        SettingsAsync($"history/{Uri.EscapeDataString(source)}/threads", token);

    public async Task<Dictionary<string, string>> ImportHistoryThreadsAsync(string source,
        Dictionary<string, string> selection, CancellationToken token)
    {
        var response = await PostWorkspaceAsync($"history/{Uri.EscapeDataString(source)}",
            selection.Select(pair => new { id = pair.Key, path = pair.Value }), token);
        var saved = response.Deserialize<Dictionary<string, string>>()!;
        if (saved.Count > 0)
            await WorkspaceActionAsync("reveal-imports", new { ids = saved.Values }, token);
        return saved;
    }

    public async Task<JsonNode> ReadWorkspaceAsync(CancellationToken token = default)
    {
        var data = await SettingsAsync("bootstrap", token);
        data["layout"] = await SettingsAsync("workspace-layout", token);
        data["decorations"] = await SettingsAsync("workspace-decorations", token);
        // Session ID → enabled schedules, so hosts can summarize removal impact.
        data["schedules"] = JsonNode.Parse(SessionSchedules) ?? new JsonObject();
        return data;
    }

    public async Task<JsonElement> WorkspaceActionAsync(string action, object? input, CancellationToken token = default)
    {
        var args = JsonSerializer.SerializeToNode(input);
        string Arg(string name) => args?[name]?.ToString() ?? "";
        var id = Arg("id");
        var folder = Arg("kind") == "workspace";
        var key = Uri.EscapeDataString(id);
        var route = (folder ? "workspaces/" : "chats/") + key;
        Task<JsonNode> Get(string path) => SettingsAsync(path, token);
        Task<JsonNode> Write(string path, HttpMethod method, object? body = null) => SettingsAsync(path, token, method, body);
        static IEnumerable<JsonNode> Rows(JsonNode data, string name) => data[name]!.AsArray().OfType<JsonNode>();
        static JsonElement Result(object? value) => JsonSerializer.SerializeToElement(value);
        await _sidebarWrite.WaitAsync(token);
        try
        {
            async Task PinSession(bool? pin)
            {
                var layout = await Get("workspace-layout");
                var pins = layout["pins"]?.AsArray().Select(x => x!.ToString()).ToList() ?? [];
                var wasPinned = pins.Remove(id);
                if (pin ?? !wasPinned) pins.Insert(0, id);
                else if (!wasPinned) return;
                layout["pins"] = JsonSerializer.SerializeToNode(pins);
                await Write("workspace-layout", HttpMethod.Put, layout);
            }

            JsonElement result = Result(true);
            switch (action)
            {
                case "fleet":
                    await Write("fleets", HttpMethod.Post, input);
                    break;
                case "limit":
                case "selection":
                case "view":
                case "toggle":
                case "reveal":
                case "reveal-imports":
                case "drop":
                {
                    var layout = await Get("workspace-layout");
                    var view = layout["nativeView"] ??= new JsonObject();
                    if (action == "selection") view["selected"] = id;
                    else if (action == "limit")
                    {
                        var limits = view["limits"] ??= new JsonObject();
                        limits[id] = args!["limit"]!.GetValue<int>();
                    }
                    else if (action == "view")
                    {
                        var field = id switch
                        {
                            "workspace" or "workspace-tree" or "flat" => "group",
                            "manual" or "updated" => "sort",
                            "hide-archived" or "show-archived" or "only-archived" => "filter",
                            _ => throw new ArgumentException("无效的视图选项。")
                        };
                        if (field == "sort" && id != view[field]?.ToString())
                            foreach (var name in layout.AsObject().Select(p => p.Key).Where(name => name.StartsWith("order.", StringComparison.Ordinal)).ToArray())
                                layout.AsObject().Remove(name);
                        view[field] = id;
                    }
                    else if (action == "drop")
                    {
                        var target = Arg("target");
                        var snapshot = await Get("bootstrap");
                        var members = Rows(snapshot, folder ? "workspaces" : "chats").ToArray();
                        var source = members.First(r => r["id"]?.ToString() == id);
                        var path = source["workspace"]?.ToString();
                        var flat = view["group"]?.ToString() == "flat";
                        string field = "workspaces";
                        if (!folder)
                        {
                            if (layout["pins"]?.AsArray().Any(x => x?.ToString() == id) == true) field = "pins";
                            else if (flat) field = "order.flat";
                            else
                            {
                                var owner = Rows(snapshot, "workspaces").FirstOrDefault(r => r["path"]?.ToString() == path);
                                field = "order." + owner?["id"];
                                members = members.Where(r => r["workspace"]?.ToString() == path).ToArray();
                            }
                        }
                        var sequence = layout[field]?.AsArray().Select(x => x!.ToString()).ToList() ?? [];
                        if (field.StartsWith("order.", StringComparison.Ordinal))
                        {
                            if (view["sort"]?.ToString() != "manual") sequence.Clear();
                            view["sort"] = "manual";
                        }
                        if (field != "pins") sequence = sequence.Concat(members.Select(r => r["id"]!.ToString())).Distinct().ToList();
                        if (target == id || !sequence.Remove(id) || !sequence.Contains(target)) throw new InvalidOperationException("无效的拖动目标。");
                        sequence.Insert(sequence.IndexOf(target) + (Arg("half") == "after" ? 1 : 0), id);
                        layout[field] = JsonSerializer.SerializeToNode(sequence);
                    }
                    else
                    {
                        var expanded = view["expanded"] ??= new JsonObject();
                        if (action == "toggle")
                        {
                            var open = args!["expanded"]!.GetValue<bool>();
                            expanded[id] = open;
                            if (!open) view["limits"]?.AsObject().Remove(id);
                        }
                        else
                        {
                            var snapshot = await Get("bootstrap");
                            var ids = action == "reveal" ? new HashSet<string> { id } : args!["ids"]!.Deserialize<HashSet<string>>()!;
                            var paths = Rows(snapshot, "chats").Where(c => ids.Contains(c["id"]!.ToString()))
                                .Select(c => c["workspace"]!.ToString()).Distinct().ToArray();
                            if (action == "reveal-imports" && view["filter"]?.ToString() == "only-archived") view["filter"] = "hide-archived";
                            foreach (var w in Rows(snapshot, "workspaces"))
                            {
                                var root = w["path"]!.ToString();
                                if (paths.Any(path => path == root || (view["group"]?.ToString() == "workspace-tree" &&
                                    path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))))
                                    expanded[w["id"]!.ToString()] = true;
                            }
                        }
                    }
                    await Write("workspace-layout", HttpMethod.Put, layout);
                    break;
                }
                case "create":
                    var data = await Get("bootstrap");
                    var spaces = Rows(data, "workspaces").ToArray();
                    var chats = Rows(data, "chats").Where(c => c["archived"]?.GetValue<bool>() != true).ToArray();
                    var space = id.Length > 0 ? spaces.FirstOrDefault(w => w["id"]?.ToString() == id)
                        : chats.Select(c => spaces.FirstOrDefault(w => w["path"]?.ToString() == c["workspace"]?.ToString()))
                            .FirstOrDefault(w => w != null) ?? spaces.FirstOrDefault(w => w["id"]?.ToString() == "default");
                    if (space == null) throw new InvalidOperationException("请选择已授权的工作区。");
                    var prefs = await Get("preferences");
                    var preset = prefs["values"]?["permission"]?["defaultPreset"]?.ToString() ?? "workspace-write";
                    var grouped = data["fleets"]?.AsArray().OfType<JsonObject>()
                        .SelectMany(f => f["members"]!.AsArray().Select(m => m!.ToString()).Append(f["leader"]!.ToString())).ToHashSet();
                    var draft = chats.FirstOrDefault(c => grouped?.Contains(c["id"]!.ToString()) != true && c["blank"]?.GetValue<bool>() == true && c["active"] == null &&
                        preset != "danger-full-access" && c["permission"]?.ToString() == preset && c["workspace"]?.ToString() == space["path"]?.ToString());
                    if (draft != null && args?["fresh"]?.GetValue<bool>() != true) return Result(draft["id"]);
                    var options = Rows(data, "models").Select(m => m["id"]!.ToString()).ToArray();
                    var model = data["defaultModel"]?.ToString();
                    if (model == null || !options.Contains(model)) model = options.FirstOrDefault();
                    if (model == null) throw new InvalidOperationException("请先在设置中添加模型。");
                    var chat = await Write("chats", HttpMethod.Post, new { workspace = space["id"], model,
                        useDefaultPermission = true,
                        effort = data["defaultEffort"] });
                    result = Result(chat["id"]);
                    break;
                case "fork":
                    var fork = await Write(route + "/fork", HttpMethod.Post, new { });
                    if (fork["id"] == null) throw new InvalidOperationException("没有可分叉的已结束回合。");
                    result = Result(fork["id"]);
                    break;
                case "rename":
                    if (args?["title"] == null)
                    {
                        var snapshot = await Get("bootstrap");
                        var items = Rows(snapshot, folder ? "workspaces" : "chats");
                        var current = items.First(x => x["id"]!.ToString() == id);
                        var initial = current[folder ? "name" : "title"]?.ToString() ?? "";
                        return Result(new { caption = folder ? "重命名工作区" : "重命名会话", field = folder ? "工作区名称" : "会话名称",
                            initial, stored = folder ? initial : null, cancel = "取消", confirm = "重命名",
                            conflicts = items.Where(x => folder && x != current).Select(x => new { name = x["name"], error = $"已存在名为「{x["name"]}」的工作区。" }) });
                    }
                    await Write(route, HttpMethod.Patch, new { title = Arg("title") });
                    break;
                case "icon":
                case "pin" when folder:
                    var settings = await Get("workspace-decorations");
                    var decorations = settings["decorations"] ??= new JsonObject();
                    var item = decorations["local:" + id] ??= new JsonObject();
                    if (action == "icon")
                    {
                        if (args?["icon"] is { } icon) item["icon"] = icon.DeepClone();
                        else item.AsObject().Remove("icon");
                        result = Result(new { icon = item["icon"] });
                    }
                    else if (item["pinned"]?.GetValue<bool>() == true) item.AsObject().Remove("pinned");
                    else item["pinned"] = true;
                    await Write("workspace-decorations", HttpMethod.Put, settings);
                    break;
                case "pin":
                    await PinSession(null);
                    break;
                case "archive":
                    var archived = args?["archived"]?.GetValue<bool>() == true;
                    if (!archived)
                    {
                        var current = Rows(await Get("bootstrap"), "chats").First(x => x["id"]!.ToString() == id);
                        var schedules = JsonNode.Parse(SessionSchedules)?[id] as JsonArray;
                        if (current["active"] != null || schedules?.Count > 0)
                            return Result(new { title = "停止活动并归档会话？", confirm = "停止并归档", cancel = "取消",
                                message = string.Join("\n", new[] { Arg("title"), current["active"] != null ? "正在运行的回合" : null,
                                    schedules?.Count > 0 ? $"自动化任务 · {schedules.Count}" : null }.Where(s => s != null)) });
                    }
                    await Write(route, HttpMethod.Patch, new { archived = !archived });
                    if (!archived) await PinSession(false);
                    break;
                case "stop":
                    await Write(route + "/stop-and-archive", HttpMethod.Post, new { });
                    await PinSession(false);
                    break;
                case "delete" when folder:
                case "delete-archived" when !folder:
                    await Write(route, HttpMethod.Delete);
                    break;
                default: throw new ArgumentException("未知的工作区操作。");
            }
            if (action is not ("selection" or "limit")) NotifySessionsChanged();
            return result;
        }
        finally { _sidebarWrite.Release(); }
    }
}
