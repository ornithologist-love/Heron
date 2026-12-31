// The address book grants names for messaging, never permission to read another transcript.
internal sealed record FleetLookup(string Group, string Query, string? Candidate = null, bool CarryContext = false);
internal sealed record FleetAddress(string SessionID, string Name, string Fleet, string Role, bool Busy);
internal sealed record FleetSearch(string Status, FleetAddress[] Candidates, bool CanAskLeader);
internal sealed record FleetRouting(FleetDirectory Directory, string Source, string? Group, string? Leader,
    WebPrompt Prompt, WebAccess Access, FleetAddress[] DirectoryAtStart)
{
    internal bool Resolving => Prompt.Origin?.Lookup != null;
    internal bool CarryContext => Prompt.UseFleetSkill && !Prompt.DiscoveryOnly &&
        (Prompt.FleetRefs is { Length: > 0 } || Prompt.Files is { Length: > 0 });
    internal FleetSearch Find(string? query) => Directory.Find(this, query);
    internal object Send(string target, string? message, CancellationToken token) =>
        Directory.Route(this, target, message, token);
}

internal sealed partial class FleetDirectory
{
    // An explicit name exposes only another Fleet's entry point, never its members.
    // A short Latin name (e.g. "art") inside another word is not an explicitly named Fleet.
    private static bool Named(string text, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        for (var i = 0; (i = text.IndexOf(name, i, StringComparison.OrdinalIgnoreCase)) >= 0; i++)
        {
            var end = i + name.Length;
            if (i > 0 && Word(name[0]) && Word(text[i - 1])) continue;
            if (end < text.Length && Word(name[^1]) && Word(text[end])) continue;
            return true;
        }
        return false;
    }

    private static bool SameName(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesAddress(FleetAddress address, string name) =>
        SameName(address.Name, name) || address.Role == "leader" &&
        (SameName(address.Name + "组", name) || SameName(address.Name, name + "组"));

    private IEnumerable<FleetAddress> Addresses(string source, Fleet? own, WebPrompt prompt)
    {
        var lookup = prompt.Origin?.Lookup;
        foreach (var group in Groups)
        {
            var local = own?.ID == group.ID;
            if (!local && !Named(lookup?.Query ?? prompt.Text, group.Name)) continue;
            foreach (var id in local ? group.Members.Prepend(group.Leader) : [group.Leader])
            {
                if (id == source || id == prompt.Origin?.SessionID || !Present(id)) continue;
                var chat = chats[id];
                var leader = id == group.Leader;
                yield return new(id, leader ? group.Name : chat.Document.Title, group.Name,
                    leader ? "leader" : "member", chat.Active || chat.Document.Queue.Length > 0);
            }
        }
    }

    // Called under the workspace admission lock. A received message cannot start a new chain.
    internal FleetRouting? Routing(string source, WebPrompt prompt, WebAccess access)
    {
        if (!access.Host || access.WorkspaceRelay || prompt.Schedule != null || prompt.FleetTargets != null ||
            prompt.Origin is { Lookup: null } || prompt.FleetRefs is { Length: > 0 } && !prompt.UseFleetSkill && prompt.Origin == null)
            return null;
        var own = Owner(source);
        if (prompt.Origin is { Lookup: { } lookup } origin &&
            (own?.ID != lookup.Group || own.Leader != source || !own.Members.Contains(origin.SessionID)))
            throw new InvalidOperationException(Tr("fleet.changed"));
        var entries = Addresses(source, own, prompt).ToArray();
        if (own == null && !prompt.UseFleetSkill && entries.Length == 0) return null;
        return new(this, source, own?.ID, own?.Leader, prompt, access.ForDelegation(models().Options), entries);
    }

    internal FleetSearch Find(FleetRouting route, string? query)
    {
        lock (workspaces.Sync)
        {
            var own = Owner(route.Source);
            if (own?.ID != route.Group || own?.Leader != route.Leader || !Present(route.Source) ||
                route.Resolving && !own!.Members.Contains(route.Prompt.Origin!.SessionID))
                return new("changed", [], false);
            var name = query?.Trim() ?? "";
            var entries = Addresses(route.Source, own, route.Prompt).ToArray();
            // Never silently select a newly added, renamed or replacement recipient in a running turn.
            if (!entries.Select(a => a with { Busy = false }).SequenceEqual(route.DirectoryAtStart.Select(a => a with { Busy = false })))
                return new("changed", [], false);
            var delegateLookup = !route.Resolving && own != null && own.Leader != route.Source;
            if (name.Length == 0) return new("directory", entries.Take(50).ToArray(), delegateLookup);
            var exact = entries.Where(a => MatchesAddress(a, name) ||
                a.SessionID == route.Leader && name is "主会话" or "主Agent" or "leader").ToArray();
            if (exact.Length != 0) return new(exact.Length == 1 ? "exact" : "ambiguous", exact.Take(16).ToArray(), false);
            var matches = entries.Where(a => a.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).Take(16).ToArray();
            return new(matches.Length > 1 ? "ambiguous" : "not_found", matches, delegateLookup && matches.Length <= 1);
        }
    }

    internal object Route(FleetRouting route, string target, string? message, CancellationToken token)
    {
        lock (workspaces.Sync)
        {
            token.ThrowIfCancellationRequested();
            var query = target?.Trim() ?? "";
            var input = route.Prompt;
            var body = route.Resolving ? input.Text : message;
            if (query.Length is 0 or > 160 || string.IsNullOrWhiteSpace(body) || body.Length > 500_000)
                return new { status = "invalid_input" };
            var result = Find(route, query);
            if (result.Status != "exact" && !result.CanAskLeader) return result;
            if (input.DiscoveryOnly) return new { status = "discovery_only" };
            if (route.CarryContext && !input.InputText.Contains(body, StringComparison.Ordinal))
                return new { status = "verbatim_required", hint = "Quote only the original message from the user. References and attachments travel separately." };
            var lookup = result.Status == "exact" ? null :
                new FleetLookup(route.Group!, query, result.Candidates.SingleOrDefault()?.SessionID, route.CarryContext);
            var id = lookup != null ? route.Leader! : result.Candidates[0].SessionID;
            if (input.Origin?.Lookup is { } requested)
            {
                // The lead chooses the full name. Recheck the original spelling and identity,
                // including the case where the lookup waited in the lead's queue.
                var original = Find(route, requested.Query);
                if (original.Candidates is not [var only] || only.SessionID != id ||
                    requested.Candidate != null && requested.Candidate != id)
                    return new { status = "unconfirmed" };
            }
            else if (!Named(input.Text, query) && (lookup != null || !Named(input.Text, result.Candidates[0].Name)))
                return new { status = "not_addressed" };
            var agent = Get(route.Source);
            if (agent.Running?.ID != input.ID) throw new InvalidOperationException(Tr("fleet.changed"));
            var plan = CreatePlan(agent.Document, input.ID, Owner(route.Source), true, [id], route.Access);
            var member = plan.Members[0];
            var origin = input.Origin is { Lookup: not null } sender
                ? sender with { Lookup = null, Via = new(route.Source, plan.Name) }
                : new FleetOrigin(route.Source, input.ID, plan.Name, false, Async: true, Lookup: lookup);
            var outgoing = FleetDelivery.Outgoing(plan with { Source = origin.SessionID, Turn = origin.TurnID }, member, body)
                with { Manual = false, Async = true, Lookup = lookup?.Query, Via = origin.Via };
            // Keep @ references and attachments on the original turn during lookup. The lead
            // only needs the requested name and the message, even if it queues or restarts.
            var refs = lookup == null && route.CarryContext ? input.FleetRefs : null;
            var files = lookup == null && route.CarryContext ? input.Files : null;
            var source = Get(origin.SessionID);
            lock (source.Sync)
            {
                using var transcript = source.Document.Transcript.Open();
                var round = source.Document.Rounds.LastOrDefault(r => r.ID == origin.TurnID);
                if (round == null) return new { status = "changed" };
                var rows = round.Deliveries ??= [];
                if (rows.Any(row => row.SessionID == id || row.Via?.SessionID == id))
                    return new { status = "already_sent", recipient = member.Name };
                var prior = route.Resolving ? rows.FindIndex(row => row.TurnID == input.ID && row.Awaiting &&
                    row.SessionID == route.Source && row.Lookup == input.Origin!.Lookup!.Query) : -1;
                if (route.Resolving && prior < 0) return new { status = "changed" };
                if (prior < 0 && rows.Count >= 16) return new { status = "limit" };
                if (input.Origin?.Lookup?.CarryContext == true)
                {
                    var user = round.Items.FirstOrDefault(i => i.Role == "user" && i.ID == origin.TurnID);
                    if (user == null) return new { status = "changed" };
                    refs = user.Refs?.Select(r => r.SessionID).ToArray();
                    files = source.Replay(user).Files;
                }
                // The final recipient replaces the lookup. A later acknowledgement from the
                // leader can no longer overwrite the actual reply on the original sender's turn.
                if (prior < 0) rows.Add(outgoing);
                else rows[prior] = outgoing;
                source.SaveDelivery(round);
            }
            try
            {
                var prompt = new WebPrompt(outgoing.TurnID, body, files) { Origin = origin, FleetRefs = refs };
                var run = Start(plan, member, outgoing.TurnID, body, token, prompt);
                return new { status = lookup != null ? "looking_up" : run == null ? "queued" : "sent",
                    recipient = member.Name, turnID = outgoing.TurnID };
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Update(origin, id, outgoing.TurnID, error is OperationCanceledException ? "cancelled" : "failed");
                if (error is OperationCanceledException) throw;
                return new { status = "failed", recipient = member.Name };
            }
        }
    }
}
