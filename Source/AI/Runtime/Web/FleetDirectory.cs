using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;

// Preserve editable text/emoji alongside the same thumbnail used by both sidebars.
internal sealed record FleetIconLabel(string? Text = null, string? Color = null, string? Emoji = null);

internal sealed record Fleet(string ID, string Name, string Leader, string[] Members,
    string? Color = null, string? Icon = null, FleetIconLabel? IconLabel = null)
{
    public bool Contains(string id) => Leader == id || Members.Contains(id);
}

internal sealed record FleetEdit(string Action, string? ID = null, string? SessionID = null, string? Name = null,
    string[]? Members = null, string? From = null, string? Color = null, string? Icon = null,
    FleetIconLabel? IconLabel = null, string? Anchor = null, bool After = false);

// The workspace admission lock also orders membership changes and dispatch.
// A Fleet references ordinary chats. It never owns their files, settings or history.
internal sealed class FleetDirectory(WebSettings settings, Workspaces workspaces,
    ConcurrentDictionary<string, WebChat> chats, Func<WebModels> models)
{
    private string Path => System.IO.Path.Combine(settings.WebState, "fleets.json");
    private Fleet[]? _groups;
    private Fleet[] Groups => _groups ??= (TurnStore.Read<Fleet[]>(Path) ?? [])
        .Where(g => Present(g.Leader)).Select(g => g with { Members = g.Members.Where(Present).ToArray() }).ToArray();

    private bool Present(string id) => chats.TryGetValue(id, out var chat) &&
        chat.Document is { Deleted: false, Archived: false, ParentSessionId: null, DSHSource: null };

    public Fleet[] List()
    {
        lock (workspaces.Sync) return Groups;
    }

    private Fleet? Owner(string id) => Groups.FirstOrDefault(g => g.Contains(id));
    private WebChat Get(string id)
    {
        if (!Present(id)) throw new InvalidOperationException(Tr("fleet.unavailable"));
        return chats[id];
    }

    private void ValidateLeader(string id)
    {
        if (models().Get(Get(id).Document.Model).Agent?.Protocol == "ag-ui")
            throw new InvalidOperationException(Tr("fleet.unsupportedLeader"));
    }

    private void Save(IEnumerable<Fleet> groups)
    {
        var next = groups.ToArray();
        TurnStore.Write(Path, next);
        _groups = next;
    }

    private static bool ValidIcon(string? icon)
    {
        if (icon is null or "users" or "code" or "globe" or "database" or "branch" or "checklist" or "shield")
            return true;

        // The shared workspace rasterizer produces 64 px thumbnails. Never persist a path or a remote URL.
        const string prefix = "data:image/png;base64,";
        if (icon.Length > 32768 || !icon.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var bytes = new byte[icon.Length * 3 / 4];
        ReadOnlySpan<byte> header = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 64, 0, 0, 0, 64];
        return Convert.TryFromBase64Chars(icon.AsSpan(prefix.Length), bytes, out var count)
            && bytes.AsSpan(0, count).StartsWith(header);
    }

    private static bool ValidColor(string color) =>
        color.Length == 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);

    private static bool ValidLabel(string? icon, FleetIconLabel? label) => label == null ||
        (icon?.StartsWith("data:image/png;base64,", StringComparison.Ordinal) == true && label switch
        {
            { Text: { Length: > 0 and <= 4 } text, Color: { } color, Emoji: null } =>
                ValidColor(color) && !string.IsNullOrWhiteSpace(text) && text.EnumerateRunes().Count() <= 2,
            { Emoji.Length: > 0 and <= 16, Text: null, Color: null } => true,
            _ => false
        });

    // Resolve the anchor after removing the moving session so both directions use the same index.
    private static string[] MoveMember(string[] members, string id, string? anchor, bool after)
    {
        var next = members.Where(member => member != id).ToList();
        var index = anchor == null ? next.Count : next.IndexOf(anchor);
        if (index < 0) throw new InvalidOperationException(Tr("fleet.changed"));
        next.Insert(index + (anchor != null && after ? 1 : 0), id);
        return [..next];
    }

    public object Edit(FleetEdit edit)
    {
        if (edit.Action is "create" or "appearance" &&
            ((edit.Color is { } color && !ValidColor(color)) || !ValidIcon(edit.Icon) || !ValidLabel(edit.Icon, edit.IconLabel)))
            throw new ArgumentException(Tr("fleet.invalidAppearance"));

        lock (workspaces.Sync)
        {
            var id = edit.SessionID ?? "";
            var name = edit.Name?.Trim() ?? "";
            if (edit.Action is "create" or "rename" && (name.Length is 0 or > 80 || name.Any(char.IsControl)))
                throw new ArgumentException(Tr("fleet.invalidName"));
            Fleet Find(string? key) => Groups.FirstOrDefault(g => g.ID == key) ??
                throw new InvalidOperationException(Tr("fleet.changed"));
            void Replace(Fleet updated) => Save(Groups.Select(g => g.ID == updated.ID ? updated : g));

            switch (edit.Action)
            {
                case "create":
                    ValidateLeader(id);
                    var members = edit.Members ?? [];
                    if (members.Contains(id) || members.Distinct().Count() != members.Length)
                        throw new ArgumentException(Tr("fleet.invalidSelection"));
                    foreach (var entry in members.Prepend(id))
                    {
                        Get(entry);
                        if (Owner(entry) != null) throw new InvalidOperationException(Tr("fleet.changed"));
                    }
                    var created = new Fleet(Guid.NewGuid().ToString("D"), name, id, members, edit.Color, edit.Icon, edit.IconLabel);
                    Save(Groups.Append(created));
                    return created;
                case "add":
                    var destination = Find(edit.ID);
                    if (edit.Members is not { Length: > 0 } additions || additions.Distinct().Count() != additions.Length)
                        throw new ArgumentException(Tr("fleet.invalidSelection"));
                    foreach (var member in additions)
                    {
                        Get(member);
                        if (Owner(member) != null) throw new InvalidOperationException(Tr("fleet.changed"));
                    }
                    Replace(destination with { Members = [..destination.Members, ..additions] });
                    break;
                case "move":
                    Get(id);
                    var from = Owner(id);
                    if (from?.ID != edit.From) throw new InvalidOperationException(Tr("fleet.changed"));
                    if (from?.Leader == id) throw new InvalidOperationException(Tr("fleet.replaceFirst"));
                    var to = edit.ID == null ? null : Find(edit.ID);
                    if (to == null && edit.Anchor != null) throw new InvalidOperationException(Tr("fleet.changed"));
                    if (from == to && edit.Anchor == null) break;
                    var moved = to == null ? [] : MoveMember(to.Members, id, edit.Anchor, edit.After);
                    if (to != null && from == to && to.Members.SequenceEqual(moved)) break;
                    Save(Groups.Select(g => g == to ? g with { Members = moved }
                        : g == from ? g with { Members = g.Members.Where(x => x != id).ToArray() } : g));
                    break;
                case "lead":
                    var current = Find(edit.ID);
                    if (!current.Members.Contains(id)) throw new InvalidOperationException(Tr("fleet.changed"));
                    ValidateLeader(id);
                    Replace(current with { Leader = id, Members = current.Members.Select(x => x == id ? current.Leader : x).ToArray() });
                    break;
                case "appearance":
                    Replace(Find(edit.ID) with { Color = edit.Color, Icon = edit.Icon, IconLabel = edit.IconLabel });
                    break;
                case "rename":
                    Replace(Find(edit.ID) with { Name = name });
                    break;
                case "dissolve":
                    var removed = Find(edit.ID);
                    Save(Groups.Where(g => g != removed));
                    break;
                default:
                    throw new ArgumentException(Tr("fleet.invalidSelection"));
            }
            return new { ok = true };
        }
    }

    public void CheckArchive(string id)
    {
        lock (workspaces.Sync)
            if (Owner(id)?.Leader == id) throw new InvalidOperationException(Tr("fleet.replaceFirst"));
    }

    public object Archive(WebChat chat, EditChat edit)
    {
        lock (workspaces.Sync)
        {
            var id = chat.Document.ID;
            CheckArchive(id);
            var result = chat.Edit(edit);
            if (Owner(id) is { } group)
                Save(Groups.Select(g => g == group ? g with { Members = g.Members.Where(x => x != id).ToArray() } : g));
            return result;
        }
    }

    // Called during admission, before a turn is persisted. An empty explicit selection means solo.
    internal FleetPlan? Plan(WebChat source, WebPrompt prompt, WebAccess access, ChannelModel model)
    {
        if (prompt.Origin != null || prompt.Schedule != null || prompt.FleetTargets is { Length: 0 }) return null;
        var chat = source.Document;
        var group = Owner(chat.ID);
        bool manual = prompt.FleetTargets != null;
        if (!manual && group?.Leader != chat.ID) return null;
        if (!manual && model.Agent?.Protocol == "ag-ui") throw new InvalidOperationException(Tr("fleet.unsupportedLeader"));
        var ids = prompt.FleetTargets ?? group!.Members;
        if (manual && (ids.Length is 0 or > 16 || ids.Contains(chat.ID) || ids.Distinct().Count() != ids.Length ||
                prompt.Files?.Length > 0))
            throw new ArgumentException(Tr("fleet.invalidSelection"));
        var catalog = models();
        var members = ids.Select(id =>
        {
            var target = Get(id);
            var doc = target.Document;
            var owner = Owner(id);
            return new FleetMember(id, owner?.Leader == id ? owner.Name : doc.Title, doc.Model,
                doc.Workspace, target.Permission, target.Active || doc.Queue.Length > 0, owner?.ID);
        }).ToArray();
        return new FleetPlan(group?.ID, group?.Leader == chat.ID ? group.Name : chat.Title,
            chat.ID, prompt.ID, manual, members, access.ForDelegation(catalog.Options), this);
    }

    // A target must still be the same chat on the same route. Check and start in one admission.
    internal BrowserRun Start(FleetPlan plan, FleetMember member, string taskID, string text, CancellationToken token)
    {
        lock (workspaces.Sync)
        {
            token.ThrowIfCancellationRequested();
            var source = Get(plan.Source);
            var group = Owner(plan.Source);
            if (group?.ID != plan.Group || !plan.Manual && (group?.Leader != plan.Source || !group.Members.Contains(member.ID))
                || Owner(member.ID)?.ID != member.Group || source.Running?.ID != plan.Turn)
                throw new InvalidOperationException(Tr("fleet.changed"));
            var target = Get(member.ID);
            lock (target.Sync)
            {
                var doc = target.Document;
                if (doc.Model != member.Model || doc.Workspace != member.Workspace || target.Permission != member.Permission)
                    throw new InvalidOperationException(Tr("fleet.changed"));
                if (target.Active || doc.Queue.Length != 0 || doc.NextStep.Length != 0)
                    throw new InvalidOperationException(Tr("fleet.busy"));
                using var transcript = doc.Transcript.Open();
                if (target.Received(taskID)) throw new InvalidOperationException(Tr("fleet.duplicate"));
                var origin = new FleetOrigin(plan.Source, plan.Turn, plan.Name, plan.Manual);
                var prompt = new WebPrompt(taskID, text, Permission: target.Permission) { Origin = origin };
                workspaces.Start(target, prompt, models(), null, delegated: plan.Access);
                return target.Running is { } run && run.ID == taskID ? run :
                    throw new InvalidOperationException(Tr("fleet.changed"));
            }
        }
    }
}

internal sealed record FleetOrigin(string SessionID, string TurnID, string Name, bool Manual);
internal sealed record FleetMember(string ID, string Name, string Model, string Workspace, string Permission, bool Busy, string? Group);
internal sealed record FleetPlan(string? Group, string Name, string Source, string Turn, bool Manual,
    FleetMember[] Members, WebAccess Access, FleetDirectory Directory);
internal sealed record FleetDelivery(string SessionID, string TurnID, string Name, string Task, string Status, string? Result = null);
