// Per-session workspace permission. Scheduled turns never elevate to full access.
internal readonly record struct ChatPermission(bool ReadOnly, bool Confirmed = false)
{
    public const string FullAccess = "danger-full-access";
    internal bool Allows(WebAccess access) => !Confirmed || access.CanUseConfirmed;
    public string Name => Confirmed ? FullAccess : ReadOnly ? "read-only" : "workspace-write";
    public string Effective(WebAccess access) => Name;

    internal static ChatPermission Restore(ChatDocument doc, WebSettings settings) =>
        new(doc.ReadOnly, doc.ConfirmedFullAccess && !doc.Archived && !doc.Deleted && !settings.GatewayOnly);

    private static bool SupportsFullAccess(ChannelModel model, WebAccess access) =>
        access.CanUseConfirmed && (model.LocalHarness || model.Agent is { Protocol: "codex" or "acp" });

    internal static ChatPermission Create(CreateChat input, ChannelModel model, WebAccess access, Func<string?> preset)
    {
        if (!input.UseDefaultPermission || !access.Host || input.Preview || input.History != null || input.Automation != null)
            return new(input.ReadOnly);
        return preset() switch
        {
            null or "workspace-write" => new(false),
            "read-only" => new(true),
            FullAccess when SupportsFullAccess(model, access) => new(true, true),
            FullAccess => new(true),
            _ => new(input.ReadOnly)
        };
    }

    internal ChatPermission Fork(ChannelModel model, WebAccess access) =>
        new(ReadOnly || Confirmed, Confirmed && SupportsFullAccess(model, access));

    internal ChatPermission Change(ChatConfiguration input, ChannelModel model, WebAccess access, bool active)
    {
        if (!Allows(access)) throw new UnauthorizedAccessException();
        if (input.Permission == null)
        {
            if (!Confirmed || SupportsFullAccess(model, access)) return this;
            if (active) throw new InvalidOperationException(Tr("web.preserveAccess"));
            return new(true);
        }
        if (active) throw new InvalidOperationException(Tr("web.busy"));
        if (!model.LocalHarness && model.Agent?.Protocol == "ag-ui") throw new InvalidOperationException(Tr("web.external"));
        return input.Permission switch
        {
            "read-only" => new(true),
            "workspace-write" => new(false),
            FullAccess when !input.ConfirmFullAccess || !SupportsFullAccess(model, access) => throw new UnauthorizedAccessException(),
            FullAccess => new(true, true),
            _ => throw new ArgumentException(Tr("web.invalidPermission"))
        };
    }

    internal void ValidateTurn(WebAccess access, ChannelModel model, WebPrompt? input, bool busy, bool queued)
    {
        if (busy) access.RequireHost();
        if (!Allows(access)) throw new UnauthorizedAccessException();
        var permission = Effective(access);
        if (permission == FullAccess && !(queued && model.Gateway) && !SupportsFullAccess(model, access))
            throw new UnauthorizedAccessException();
        if (input is { Schedule: null } && (permission == FullAccess || input.Permission != null) && input.Permission != permission)
            throw new InvalidOperationException(Tr("web.permissionChanged"));
    }
}

// Effective turn capabilities for a batch, including automatic queue drains.
internal readonly struct TurnAccess
{
    internal bool Scheduled { get; }
    internal bool FullAccess { get; }
    internal bool ReadOnly { get; }
    internal bool LocalModel { get; }
    internal bool PersonalSkills { get; }
    internal bool Jobs { get; }
    internal bool Desktop { get; }
    internal bool RemoteDesktop { get; }
    internal bool LocalAgents => Desktop && !Scheduled;

    internal TurnAccess(ChatPermission session, WebAccess access, ChannelModel model, WebPrompt[] batch, bool queued)
    {
        var prompt = batch[0];
        Scheduled = prompt.Schedule != null;
        FullAccess = !Scheduled && session.Effective(access) == ChatPermission.FullAccess;
        ReadOnly = Scheduled ? session.ReadOnly || prompt.Permission != "workspace-write" : session.ReadOnly && !FullAccess;
        Jobs = FullAccess && session.Confirmed && !queued;
        LocalModel = !queued && !model.Gateway && access.LocalModel;
        var interactive = !Scheduled && access.Host;
        PersonalSkills = interactive && batch.All(p => p.LocalSkills);
        RemoteDesktop = interactive && !ReadOnly && batch.All(p => p.RemoteDesktopAccess);
        Desktop = RemoteDesktop || (interactive && batch.All(p => p.LocalOrigin));
    }
}
