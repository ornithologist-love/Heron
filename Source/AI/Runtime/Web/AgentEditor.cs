using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Heron.AI.Workflow;

internal sealed record DelegationDefaults(string? ModelID = null, int Parallelism = 4, bool ReadOnly = false)
{
    public static string FileName(string state) => Path.Combine(state, "delegation.json");
    public static DelegationDefaults Load(string state) => TurnStore.Read<DelegationDefaults>(FileName(state)) ?? new();
}

internal static class AgentEditor
{
    internal sealed record Change(string Revision, string? Original, JsonElement? Definition);

    public static void Register(WebApplication app, WebSettings settings)
    {
        var gate = new object();
        var file = AgentCatalog.RoleFile(settings.State);
        const string path = "/api/agent-definitions";
        app.MapPost(path + "/defaults", (HttpContext ctx, DelegationDefaults defaults) =>
        {
            WorkspaceFiles.Local(ctx);
            if (WebHost.Remote(ctx)) throw new UnauthorizedAccessException();
            if (defaults.Parallelism is < 1 or > 16 || defaults.ModelID is { Length: 0 or > 128 })
                return Results.BadRequest(new { error = "请选择有效的模型和 1–16 的并行度。" });
            lock (gate)
            {
                Directory.CreateDirectory(settings.State);
                TurnStore.Write(DelegationDefaults.FileName(settings.State), defaults);
            }
            return Results.Json(defaults, Bridge.Json);
        });
        app.MapGet(path, (HttpContext ctx) => Apply(ctx, null));
        app.MapPost(path, (HttpContext ctx, Change change) => Apply(ctx, change));

        IResult Apply(HttpContext ctx, Change? change)
        {
            WorkspaceFiles.Local(ctx);
            if (WebHost.Remote(ctx)) throw new UnauthorizedAccessException();
            lock (gate)
            {
                try
                {
                    var entries = TurnStore.Read<List<JsonElement>>(file) ?? [];
                    var plugins = settings.Plugins.RoleFiles;
                    var catalog = AgentCatalog.Preview(JsonSerializer.SerializeToUtf8Bytes(entries, Bridge.Json), plugins);
                    static string Name(JsonElement entry) => entry.Deserialize<AgentDefinition>(Bridge.Json)?.Name
                        ?? throw new InvalidDataException("Missing agent name.");
                    bool Editable(string name) => !catalog.IsBuiltIn(name) && entries.Any(e => Name(e) == name);
                    if (change != null)
                    {
                        if (change.Revision != TurnStore.Hash(entries))
                            return Results.Conflict(new { error = "配置已在其他地方修改，请刷新后重试。" });
                        if (change.Original == null && change.Definition == null ||
                            change.Original != null && !Editable(change.Original))
                            return Results.BadRequest(new { error = "只能修改自定义 Agent。" });
                        var index = entries.FindIndex(e => Name(e) == change.Original);
                        if (change.Definition is { } value)
                        {
                            var name = Name(value);
                            if (catalog.IsBuiltIn(name) || change.Original != null && change.Original != name)
                                return Results.BadRequest(new { error = "不能修改 Agent ID。" });
                            if (index < 0) entries.Add(value);
                            else entries[index] = value;
                        }
                        else
                        {
                            if (catalog.Roles.Values.Any(r => r.Delegates?.Contains(change.Original!) == true))
                                return Results.Conflict(new { error = "该 Agent 仍在其他角色的委派名单中，请先解除引用。" });
                            entries.RemoveAt(index);
                        }
                        catalog = AgentCatalog.Preview(JsonSerializer.SerializeToUtf8Bytes(entries, Bridge.Json), plugins);
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                        TurnStore.Write(file, entries);
                    }
                    return Results.Json(new
                    {
                        defaults = DelegationDefaults.Load(settings.State),
                        revision = TurnStore.Hash(entries),
                        agents = catalog.Roles.Values.Select(role => new
                        {
                            definition = role,
                            source = catalog.IsBuiltIn(role.Name) ? "builtin" : Editable(role.Name) ? "custom" : "plugin"
                        })
                    }, Bridge.Json);
                }
                catch (Exception e) when (e is InvalidDataException or JsonException)
                {
                    return Results.BadRequest(new { error = "Agent 配置无效，请检查 ID 是否重复、权限与执行器是否匹配。" });
                }
            }
        }
    }
}
