using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Shell;
using HeronAI.Facade;

namespace HeronAI.Sidebar;

public sealed partial class SidebarCommands(AIRuntime runtime, AIView page, Action navigate,
    Func<string, string?>? sourceIcon = null)
{
    private readonly Dictionary<string, (string Kind, string Id)> _menus = [];
    private readonly Dictionary<string, (string Action, object Target)> _pending = [];

    public async Task Activate(AISidebarRow row)
    {
        if (row.IsWorkspace)
            await runtime.WorkspaceActionAsync("toggle", new { id = row.Id, expanded = !row.Expanded });
        else if (row is AISidebarAgentRow { Id: { } child, ParentSessionID: var parent })
        {
            navigate();
            await page.RequestPresentationAsync("select-subagent", new { parentSessionId = parent, childSessionId = child });
            await RememberSelection(parent);
        }
        else if (row.Id != null)
        {
            if (row.Archived) throw new InvalidOperationException(Tr("sidebar.restoreArchivedFirst"));
            if (row.SearchResult) await runtime.WorkspaceActionAsync("reveal", new { id = row.Id });
            await Open(row.Id);
        }
    }

    public async Task Open(string id)
    {
        navigate();
        await page.OpenSessionAsync(id);
        _selectedAgent = null;
        await RememberSelection(id);
        Changed();
    }

    private readonly HashSet<string> _creating = [];
    public async Task Create(string? id = null)
    {
        if (!_creating.Add(id ?? "")) return;
        try
        {
            var created = await runtime.WorkspaceActionAsync("create", new { id, fresh = true });
            if (!string.IsNullOrEmpty(id)) await runtime.WorkspaceActionAsync("toggle", new { id, expanded = true });
            await Open(created.GetString()!);
        }
        finally { _creating.Remove(id ?? ""); }
    }

    private static JsonElement Result(object? value = null) => JsonSerializer.SerializeToElement(value);
    private async Task<JsonElement> Menu(string kind, string id, string key)
    {
        var snapshot = await runtime.ReadWorkspaceAsync();
        bool folder = kind == "workspace";
        var row = snapshot[folder ? "workspaces" : "chats"]!.AsArray().FirstOrDefault(x => x?["id"]?.ToString() == id);
        if (row == null) return Result(Array.Empty<object>());
        _menus[key] = (kind, id);
        var items = new List<object>();
        void Add(string action, string label, string image, bool separatorBefore = false, bool danger = false) =>
            items.Add(new { id = action, label, icon = new { key = "workspace." + image }, separatorBefore, danger });
        if (folder)
        {
            var source = row["source"]?.ToString();
            bool pinned = snapshot["decorations"]?["decorations"]?["local:" + id]?["pinned"]?.GetValue<bool>() == true;
            if (source is null or "$local")
                Add("pin", pinned ? Tr("sidebar.unpinWorkspace") : Tr("sidebar.pinWorkspace"), pinned ? "unpin" : "pin");
            Add("workspace.decoration/icon", Tr("sidebar.workspaceSettings"), "icon");
            if (source == "$local") Add("workspace.delete/delete", Tr("sidebar.deleteWorkspace"), "delete", true, true);
        }
        else
        {
            bool pinned = snapshot["layout"]?["pins"]?.AsArray().Any(x => x?.ToString() == id) == true;
            bool archived = row["archived"]?.GetValue<bool>() == true;
            var fleets = snapshot["fleets"]?.AsArray();
            var group = fleets?.FirstOrDefault(g => g?["leader"]?.ToString() == id || g?["members"]?.AsArray().Any(m => m?.ToString() == id) == true);
            if (group?["leader"]?.ToString() == id)
            {
                Add("fleet-add", Tr("fleet.add"), "folder");
                Add("fleet-manage", Tr("fleet.manage"), "icon");
                Add("fleet-rename", Tr("fleet.rename"), "rename");
                Add("session.id/copy", Tr("sidebar.copySessionId"), "copy", true);
                Add("fleet-dissolve", Tr("fleet.dissolve"), "delete", true, true);
                return Result(items);
            }
            if (!archived && fleets != null && !Flag(row, "dshHistory"))
            {
                if (group != null)
                {
                    Add("fleet-lead", Tr("fleet.lead"), "pin");
                    Add("fleet-remove", Tr("fleet.remove"), "folder");
                }
                else
                {
                    if (fleets.Count > 0) Add("fleet-join", Tr("fleet.join"), "folder");
                    Add("fleet-create", Tr("fleet.make"), "fork");
                }
            }
            if (!archived && group == null) Add("pin", pinned ? Tr("sidebar.unpinSession") : Tr("sidebar.pinSession"), pinned ? "unpin" : "pin");
            Add("session.rename/rename", Tr("sidebar.rename"), "rename");
            Add("fork", Tr("sidebar.forkSession"), "fork");
            Add("session.id/copy", Tr("sidebar.copySessionId"), "copy", true);
            Add("session.archive/archive", archived ? Tr("sidebar.unarchive") : Tr("sidebar.archiveSession"), archived ? "unarchive" : "archive", true);
            if (archived) Add("delete-archived", Tr("sidebar.deleteLocalSession"), "delete", false, true);
        }
        return Result(items);
    }

    private static readonly string[] IconColors = ["#2f9e64", "#2f6fde", "#8b44ac", "#d9822b", "#d64545", "#3a3a42"];
    private static readonly string[] IconEmojis = ["🍜","🎮","🧪","🛠️","🚀","📦","🧩","🔥","🌲","🏠","🤖","📊","🎨","⚙️","🧠","📝"];

    private Task<JsonElement?> PickIconAsync(Window owner, JsonElement request)
    {
        if (owner is not ShellWindow shell) throw new InvalidOperationException(Tr("sidebar.workspaceWindowUnavailable"));
        var form = Result(new
        {
            colors = IconColors, emojis = IconEmojis,
            icon = request.GetProperty("icon"), presets = request.GetProperty("presets"),
            presetTitle = request.GetProperty("presetTitle")
        });
        return WorkspaceIconDialog.PickAsync(shell, request.GetProperty("title").GetString()!,
            request.GetProperty("heading").GetString()!, form, value => RenderIconAsync(Result(value)), WorkspaceSidebarView.FleetGlyph);
    }

    private async Task<JsonElement> Icon(string id, JsonElement input)
    {
        if (!input.TryGetProperty("edit", out var edit))
        {
            var snapshot = await runtime.ReadWorkspaceAsync();
            var settings = snapshot["decorations"];
            var workspace = snapshot["workspaces"]!.AsArray().First(w => w?["id"]?.ToString() == id)!;
            var roots = (workspace["roots"]?.AsArray() ?? []).Select(r => r?["path"]?.ToString())
                .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            roots.Add(workspace["path"]?.ToString() ?? "");
            var members = snapshot["chats"]!.AsArray().OfType<JsonNode>()
                .Where(c => roots.Contains(c["workspace"]?.ToString() ?? "")).ToArray();
            var schedules = snapshot["schedules"] as JsonObject;
            var children = snapshot["workspaces"]!.AsArray().OfType<JsonNode>()
                .Where(w => w["parent"]?.ToString() == id).Select(w => w).ToArray();
            foreach (var child in children)
            {
                var childPath = child["path"]?.ToString() ?? "";
                members = [.. members, .. snapshot["chats"]!.AsArray().OfType<JsonNode>()
                    .Where(c => !members.Contains(c) && c["workspace"]?.ToString() == childPath)];
            }
            return Result(new
            {
                roots = workspace["roots"],
                renamable = workspace["source"]?.ToString() is null or "$local",
                removable = workspace["source"]?.ToString() == "$local",
                usage = new
                {
                    subWorkspaces = children.Length,
                    sessions = members.Length,
                    archived = members.Count(c => c["archived"]?.GetValue<bool>() == true),
                    running = members.Count(c => c["active"] != null),
                    schedules = members.Count(c => schedules?[c["id"]?.ToString() ?? ""] is JsonArray { Count: > 0 })
                },
                colors = IconColors,
                emojis = IconEmojis,
                icon = settings?["decorations"]?["local:" + id]?["icon"]
            });
        }
        if (edit.GetProperty("kind").GetString() == "reset") return await runtime.WorkspaceActionAsync("icon", new { id });
        var rendered = await RenderIconAsync(edit);
        return await runtime.WorkspaceActionAsync("icon", new { id, icon = rendered.GetProperty("icon") });
    }

    private async Task<JsonElement> RenderIconAsync(JsonElement edit)
    {
        var kind = edit.GetProperty("kind").GetString();
        if (kind == "reset") return Result(new { icon = (object?)null });
        if (kind == "preset") return Result(new { icon = edit });
        if (kind == "image" && edit.GetProperty("type").GetString() == "image/svg+xml")
            return await page.RequestPresentationAsync("sidebar-icon", new { preview = true, edit });
        const int size = 64;
        using var inputImage = kind == "image" ? new MemoryStream(edit.GetProperty("data").GetBytesFromBase64()) : null;
        using var image = inputImage == null ? null : new TrackedBitmap(new Bitmap(inputImage));
        var emoji = kind == "emoji" ? edit.GetProperty("emoji").GetString() : null;
        var text = kind == "text" ? string.Concat(edit.GetProperty("text").GetString()!.Trim().EnumerateRunes().Take(2)) : null;
        var color = kind == "text" ? edit.GetProperty("color").GetString() : null;
        Control visual = image != null ? new Image { Source = image, Stretch = Stretch.Uniform } :
            new Border { CornerRadius = new CornerRadius(14), Background = color == null ? null : Brush.Parse(color),
                Child = new TextBlock { Text = text ?? emoji, FontSize = emoji != null ? 50 : text?.Length > 1 ? 26 : 36,
                    FontFamily = new FontFamily(emoji != null ? "Segoe UI Emoji" : "Segoe UI, Microsoft YaHei UI"),
                    FontWeight = emoji == null ? FontWeight.Bold : FontWeight.Normal, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        visual.Measure(new Size(size, size));
        visual.Arrange(new Rect(0, 0, size, size));
        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        bitmap.Render(visual);
        using var png = new MemoryStream();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        var src = "data:image/png;base64," + Convert.ToBase64String(png.ToArray());
        return Result(new { icon = new { kind, text, emoji, color, src } });
    }

    public async Task<JsonElement> Request(string action, object? input)
    {
        var args = Result(input);
        string Arg(string field) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(field, out var v) ? v.ToString() : "";
        var key = Arg("key");
        var id = Arg("id");
        async Task PickFolders(string? target)
        {
            var owner = TopLevel.GetTopLevel(page) ?? throw new InvalidOperationException(Tr("sidebar.workspaceWindowUnavailable"));
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = target == null ? Tr("sidebar.pickWorkspace") : Tr("sidebar.addFolder"), AllowMultiple = true
            });
            try
            {
                var paths = folders.Select(folder => folder.TryGetLocalPath()).OfType<string>().ToArray();
                if (paths.Length == 0) return;
                if (target == null)
                {
                    const int maxFolders = 8;
                    if (paths.Length > maxFolders) throw new InvalidOperationException(Tr("sidebar.folderLimit", maxFolders));
                    target = await runtime.RegisterPickedWorkspaceAsync(paths[0]);
                    paths = paths[1..];
                }
                if (paths.Length > 0) await runtime.ChangeWorkspaceFoldersAsync(target, paths);
                runtime.NotifySessionsChanged();
            }
            finally { foreach (var folder in folders) folder.Dispose(); }
        }
        switch (action)
        {
            case "sidebar-folders":
                if (Arg("remove") is { Length: > 0 } remove)
                {
                    await runtime.ChangeWorkspaceFoldersAsync(id, [], remove);
                    runtime.NotifySessionsChanged();
                }
                else await PickFolders(id);
                return await Icon(id, args);
            case "sidebar-limit": return await runtime.WorkspaceActionAsync("limit", input);
            case "sidebar-icon": return await Icon(id, args);
            case "sidebar-view" when args.GetString() == "codex-history":
                navigate();
                if (page.OpenCodexDock()) return Result(true);
                return await page.RequestPresentationAsync("codex-history", null);
            case "sidebar-view": return await runtime.WorkspaceActionAsync("view", new { id = args.GetString() });
            case "fleet-move": return await runtime.WorkspaceActionAsync("fleet", input);
            case "fleet-dialog":
                navigate();
                return await page.RequestPresentationAsync(action, input);
            case "sidebar-drop": return await runtime.WorkspaceActionAsync("drop", input);
            case "sidebar-add": await PickFolders(null); break;
            case "sidebar-create":
                await Create(args.GetString());
                break;
            case "sidebar-menu": return await Menu(Arg("kind"), id, key);
            case "sidebar-dismiss": _menus.Remove(key); break;
            case "sidebar-command":
                if (!_menus.Remove(key, out var row)) break;
                if (id.StartsWith("fleet-", StringComparison.Ordinal))
                    return await Request("fleet-dialog", new { mode = id[6..], sessionId = row.Id });
                if (id is "pin" or "fork")
                {
                    var result = await runtime.WorkspaceActionAsync(id, new { kind = row.Kind, id = row.Id });
                    if (id == "fork") await Open(result.GetString()!);
                }
                break;
            case "sidebar-rename": return await runtime.WorkspaceActionAsync("rename", input);
            case "sidebar-row" when Arg("tool") == "pin": return await runtime.WorkspaceActionAsync("pin", input);
            case "sidebar-confirm":
                var op = Arg("operation");
                if (op == "settle")
                {
                    if (_pending.Remove(key, out var request) && args.GetProperty("accepted").GetBoolean())
                        await runtime.WorkspaceActionAsync(request.Action, request.Target);
                    break;
                }
                if (op == "archive")
                {
                    var prompt = await runtime.WorkspaceActionAsync("archive", input);
                    if (prompt.ValueKind != JsonValueKind.Object) break;
                    _pending[key] = ("stop", input!);
                    return prompt;
                }
                if (op == "delete-archived")
                {
                    _pending[key] = (op, new { id, kind = "session" });
                    return Result(new { title = Tr("sidebar.deleteLocalSession"), message = Tr("sidebar.confirmDeleteLocalSession", Arg("title")), confirm = Tr("sidebar.delete"), cancel = Tr("sidebar.cancel") });
                }
                if (op == "delete")
                {
                    _pending[key] = (op, new { id, kind = "workspace" });
                    return Result(new { title = Tr("sidebar.deleteWorkspace"), message = Tr("sidebar.confirmDeleteWorkspace", Arg("title")), confirm = Tr("sidebar.deleteWorkspace"), cancel = Tr("sidebar.cancel") });
                }
                break;
            default: throw new InvalidOperationException(Tr("sidebar.unknownAction"));
        }
        return Result();
    }
}
