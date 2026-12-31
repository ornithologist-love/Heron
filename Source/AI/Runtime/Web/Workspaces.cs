using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

internal sealed record RootFolder(string Label, string Path, bool UserAdded = false);
internal sealed record Candidate(string ID, string Name, bool Ready, RootFolder[] Roots, string? ProjectFile = null);
internal sealed record ProjectList(Candidate[] Candidates);
internal sealed record WorkspaceSelection(string Path);
internal sealed record WorkspaceFolders(string ID, string[] Add, string? Remove = null);
internal sealed record WorkspaceRename(string Title);
internal sealed record Workspace(string ID, string Name, string Path, RootFolder[] Roots, string? Source = null,
    string? Parent = null, long Created = 0);

internal sealed class Workspaces(WebSettings settings)
{
    // A host source is restricted to alphanumerics and dashes, so cannot replace user registrations.
    private const string Local = "$local";
    // Admission, removal and workbench operations all acquire this before WebChat.Sync.
    internal object Sync { get; } = new();
    internal FleetDirectory? Fleets { get; set; }
    private readonly string _path = Path.Combine(settings.WebState, "workspaces.json");
    private readonly string _defaultName = Path.Combine(settings.WebState, "workspace-title.json");
    private Workspace[]? _items;
    private readonly string _membersPath = Path.Combine(settings.WebState, "workspace-members.json");
    private Dictionary<string, string[]>? _members;
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // Keep user selections separate from project roots refreshed by the desktop host.
    private static string Key(Workspace item) => TurnStore.Hash(new { item.ID, item.Path });
    private Dictionary<string, string[]> Members =>
        _members ??= TurnStore.Read<Dictionary<string, string[]>>(_membersPath) ?? [];

    public Workspace[] List()
    {
        lock (Sync)
            return Registered().Select(item => Members.TryGetValue(Key(item), out var paths)
                ? item with { Roots = [.. item.Roots, .. paths.Where(path => !item.Roots.Any(r => path.Equals(r.Path, Comparison)))
                    .Select(path => new RootFolder(Path.GetFileName(path), path, true))] }
                : item).ToArray();
    }

    public Workspace ChangeFolders(WorkspaceFolders input, IEnumerable<WebChat> chats)
    {
        lock (Sync)
        {
            var item = Registered().SingleOrDefault(w => w.ID == input.ID) ?? throw new KeyNotFoundException();
            if (chats.Any(c => c.Document.Workspace == item.Path && c.Active))
                throw new InvalidOperationException("请先停止工作区内正在运行的回合。");
            var key = Key(item);
            var paths = (Members.GetValueOrDefault(key) ?? []).Where(p => !p.Equals(input.Remove, Comparison)).ToList();
            foreach (var path in input.Add)
            {
                if (!Path.IsPathFullyQualified(path) || !settings.IsWorkspace(path))
                    throw new ArgumentException("目录不可用。");
                var target = WorkspaceFiles.Resolve(path, path);
                if (!item.Roots.Any(r => r.Path.Equals(target, Comparison)) && !paths.Any(p => p.Equals(target, Comparison)))
                    paths.Add(target);
            }
            if (paths.Count + item.Roots.Length > 8) throw new ArgumentException("一个工作区最多包含 8 个目录。");
            var next = new Dictionary<string, string[]>(Members);
            if (paths.Count == 0) next.Remove(key);
            else next[key] = paths.ToArray();
            TurnStore.Write(_membersPath, next);
            _members = next;
            return List().Single(w => w.ID == item.ID);
        }
    }

    private Workspace[] Registered()
    {
        lock (Sync)
        {
            _items ??= TurnStore.Read<Workspace[]>(_path) ?? [];
            var basic = new Workspace("default", TurnStore.Read<string>(_defaultName) ?? Path.GetFileName(settings.Workspace),
                settings.Workspace, [new("workspace", settings.Workspace)]);
            // A new launch may use a different default directory with the same ID.
            // A derived registration is valid only while its original parent still contains it.
            return [basic, .. _items.Where(w => w.Parent == null ||
                (w.Parent == "default" ? Contains(basic, w) :
                    _items.Any(parent => parent.Parent == null && w.Parent == parent.ID && Contains(parent, w))))];
        }
    }

    private static bool Contains(Workspace parent, Workspace child) =>
        child.Path.StartsWith(Path.TrimEndingDirectorySeparator(parent.Path) + Path.DirectorySeparatorChar, Comparison);

    public void Start(WebChat chat, WebPrompt? prompt, WebModels models, HttpRequest? request, string? fallbackTurn = null,
        WebAccess? delegated = null)
    {
        lock (Sync)
        {
            var item = List().FirstOrDefault(w => w.Path == chat.Document.Workspace)
                ?? throw new InvalidOperationException("工作区已移除，请重新选择该目录。");
            if (item.Source == Local) Resolve(item.Path);
            chat.Start(prompt, models, request, this, fallbackTurn, delegated);
        }
    }

    // The first message identifies the batch. A repeated click cannot drain a newer queue.
    internal string? SendQueue(WebChat chat, string first, WebModels models, HttpRequest request)
    {
        lock (Sync)
        lock (chat.Sync)
        {
            if (chat.Document.Queue.FirstOrDefault()?.ID != first) return "session/queue-item-not-found";
            Start(chat, null, models, request);
            return null;
        }
    }

    // Keep the same lock order for HTTP admission, removal and automatic queue drains.
    public void Finish(WebChat chat, WebModels models, WebRound round, string status)
    {
        lock (Sync)
        lock (chat.Sync)
        {
            round.Ended = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            round.Status = status;
            if (round.GitBranch != null && (status != "completed" || round.GitBranch != CheckoutBranch.Read(chat.Document.Workspace)))
                round.GitBranch = null;
            chat.Finish(() => Start(chat, null, models, null));
            if (round.Origin is { ReturnsReply: true })
                Fleets?.Update(round.Origin, chat.Document.ID, round.ID, status,
                    status == "completed" ? WebItem.Answer(round.Items) : null);
        }
    }

    private void Save(Workspace[] next)
    {
        TurnStore.Write(_path, next);
        _items = next;
    }

    // Browser selections can narrow an authorized root, never enlarge it.
    public (Workspace Root, string Path) Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path)
            || path.Replace('\\', '/').StartsWith("//")) throw new ArgumentException("请选择受信任的本地目录。");
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = List().Where(w => w.Parent == null &&
            (target.Equals(Path.TrimEndingDirectorySeparator(w.Path), Comparison) ||
             target.StartsWith(Path.TrimEndingDirectorySeparator(w.Path) + Path.DirectorySeparatorChar, Comparison)))
            .OrderByDescending(w => w.Path.Length).FirstOrDefault() ?? throw new UnauthorizedAccessException();
        return (root, WorkspaceFiles.Resolve(root.Path, target));
    }

    public object Add(string path)
    {
        lock (Sync)
        {
            var (root, target) = Resolve(path);
            return Register(target, root.ID);
        }
    }

    // Only the desktop control endpoints admit roots selected in the native folder or Codex picker.
    public object Select(string path)
    {
        if (!settings.HasDesktop || string.IsNullOrWhiteSpace(path) ||
            !Path.IsPathFullyQualified(path) || path.Replace('\\', '/').StartsWith("//"))
            throw new UnauthorizedAccessException();
        lock (Sync)
        {
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Register(WorkspaceFiles.Resolve(target, target), null);
        }
    }

    internal void RestorePersonal(IEnumerable<(string Path, string? Title)> personal, IEnumerable<string> pinned, bool dryRun,
        string markerName = "dsh-workspaces-imported.json")
    {
        if (!dryRun && !settings.HasDesktop) return;
        var marker = Path.Combine(settings.WebState, markerName);
        if (File.Exists(marker)) return;
        // Called at startup before accepting requests. Never re-add a removed registration.
        var all = Registered().ToList();
        foreach (var (path, title) in personal)
        {
            if (all.Count(w => w.Source == Local) >= 200) break;
            if (!Path.IsPathFullyQualified(path) || path.Replace('\\', '/').StartsWith("//")) continue;
            string target;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!settings.IsWorkspace(full)) continue;
                target = WorkspaceFiles.Resolve(full, full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { continue; }
            if (all.Any(w => Path.TrimEndingDirectorySeparator(w.Path).Equals(target, Comparison))) continue;
            var name = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(target) : title.Trim();
            all.Add(new(Guid.NewGuid().ToString(), name, target, [new("workspace", target)], Local,
                Created: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
        if (dryRun) { _items = all.Skip(1).ToArray(); return; }
        if (all.Count > Registered().Length) Save(all.Skip(1).ToArray());
        var layoutPath = Path.Combine(settings.WebState, "workspace-layout.json");
        var layout = TurnStore.Read<JsonObject>(layoutPath) ?? new();
        var pins = layout["pins"] as JsonArray ?? new();
        var count = pins.Count;
        foreach (var id in pinned)
            if (!pins.Any(p => p?.ToString() == id)) pins.Add(id);
        if (pins.Count != count)
        {
            layout["pins"] ??= pins;
            TurnStore.Write(layoutPath, layout);
        }
        TurnStore.Write(marker, true);
    }

    internal void RestoreIcons(IEnumerable<(string Path, JsonObject Icon)> icons)
    {
        if (!settings.HasDesktop) return;
        var file = Path.Combine(settings.WebState, "workspace-decorations.json");
        var data = TurnStore.Read<JsonObject>(file) ?? new();
        if (data["dshIconsImported"] != null) return;
        var items = data["decorations"] ??= new JsonObject();
        foreach (var (path, icon) in icons)
        {
            if (string.IsNullOrWhiteSpace(path) || ByPath(path) is not { } space ||
                icon["src"]?.ToString() is not { Length: > 22 and < 524288 } src ||
                !src.StartsWith("data:image/png;base64,", StringComparison.Ordinal)) continue;
            var item = items["local:" + space.ID] ??= new JsonObject();
            item["icon"] ??= icon.DeepClone();
        }
        data["dshIconsImported"] = true;
        TurnStore.Write(file, data);
    }

    internal Workspace? ByPath(string path) =>
        Registered().FirstOrDefault(w => Path.TrimEndingDirectorySeparator(w.Path)
            .Equals(Path.TrimEndingDirectorySeparator(path), Comparison));

    private object Register(string path, string? parent)
    {
        var all = Registered();
        var existing = all.FirstOrDefault(w => Path.TrimEndingDirectorySeparator(w.Path).Equals(path, Comparison));
        if (existing != null) return new { workspace = existing, created = false };
        if (!settings.IsWorkspace(path) || all.Count(w => w.Source == Local) >= 200)
            throw new ArgumentException("工作区目录不可用或已达数量上限。");
        var item = new Workspace(Guid.NewGuid().ToString(), Path.GetFileName(path), path, [new("workspace", path)],
            Local, parent, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Save([.. all.Skip(1), item]);
        return new { workspace = item, created = true };
    }

    public void Rename(string id, string title)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 160 || title.Any(char.IsControl))
            throw new ArgumentException("请输入 1 到 160 个字符的工作区名称。");
        lock (Sync)
        {
            var all = Registered();
            var item = all.SingleOrDefault(w => w.ID == id) ?? throw new KeyNotFoundException();
            if (item.Source is not (null or Local)) throw new InvalidOperationException("此工作区由宿主管理。");
            if (id == "default") TurnStore.Write(_defaultName, title.Trim());
            else Save(all.Skip(1).Select(w => w.ID == id ? w with { Name = title.Trim() } : w).ToArray());
        }
    }

    public void Remove(string id, IEnumerable<WebChat> chats)
    {
        lock (Sync)
        {
            var all = Registered();
            var item = all.SingleOrDefault(w => w.ID == id) ?? throw new KeyNotFoundException();
            if (item.Source != Local) throw new InvalidOperationException("默认工作区和宿主管理的工作区无法在此移除。");
            // Only registrations are removed. Sessions keep their directory and become ungrouped.
            var revoked = all.Where(w => w.ID == id || w.Parent == id).Select(w => w.Path).ToHashSet();
            if (chats.Any(c => revoked.Contains(c.Document.Workspace) && c.Active))
                throw new InvalidOperationException("请先停止此工作区及子工作区中运行的回合。");
            var next = new Dictionary<string, string[]>(Members);
            foreach (var removed in all.Where(w => w.ID == id || w.Parent == id)) next.Remove(Key(removed));
            if (next.Count != Members.Count)
            {
                TurnStore.Write(_membersPath, next);
                _members = next;
            }
            Save(all.Skip(1).Where(w => w.ID != id && w.Parent != id).ToArray());
        }
    }

    public object Replace(string source, ProjectList list)
    {
        if (list.Candidates.Length > 200 || !Regex.IsMatch(source, @"\A[a-z0-9][a-z0-9-]{0,63}\z")) throw new ArgumentException("工作区列表无效。");
        lock (Sync)
        {
            var next = Registered().Where(w => w.Source != null && w.Source != source).ToList();
            var errors = new List<string>();
            foreach (var candidate in list.Candidates.Where(c => c.Ready))
            {
                if (string.IsNullOrWhiteSpace(candidate.ID) || string.IsNullOrWhiteSpace(candidate.Name) ||
                    candidate.Roots is not { Length: >= 1 and <= 8 } ||
                    candidate.Roots.Any(root => !Path.IsPathFullyQualified(root.Path) || !settings.IsWorkspace(root.Path)) ||
                    candidate.ProjectFile is { } project && (!Path.IsPathFullyQualified(project) ||
                        !Path.GetFullPath(project).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate.Roots[0].Path))
                        + Path.DirectorySeparatorChar, Comparison)))
                { errors.Add($"无效的工作区 {candidate.ID}"); continue; }
                var id = TurnStore.Hash(new { source, candidate.ID });
                if (next.All(w => w.ID != id))
                    next.Add(new(id, candidate.Name, Path.GetFullPath(candidate.Roots[0].Path), candidate.Roots, source));
            }
            // A removed or retargeted host root also revokes its derived registrations.
            var roots = next.Where(w => w.Parent == null).ToDictionary(w => w.ID);
            next.RemoveAll(w => w.Parent is not (null or "default") &&
                (!roots.TryGetValue(w.Parent, out var parent) || !Contains(parent, w)));
            Save(next.ToArray());
            return new { items = List(), errors };
        }
    }
}
