// ReadOnly is the persisted fallback. A shared browser tab's confirmation
// never enters the chat document, a fork, or an unattended turn.
internal readonly record struct ChatPermission(bool ReadOnly, bool Confirmed = false, Guid? Tab = null)
{
    public const string FullAccess = "danger-full-access";
    internal bool Allows(WebAccess access) => !Confirmed || access.CanUseConfirmed;
    public string Name => Confirmed ? FullAccess : ReadOnly ? "read-only" : "workspace-write";
    public string Effective(WebAccess access) => Tab is { } tab && access.Tab == tab ? FullAccess : Name;

    internal static ChatPermission Restore(ChatDocument doc, WebSettings settings) =>
        new(doc.ReadOnly, doc.ConfirmedFullAccess && !doc.Archived && !doc.Deleted && !settings.GatewayOnly);

    private static bool SupportsFullAccess(ChannelModel model, WebAccess access) => model.Gateway
        ? model.Agent == null && access.Remote && access.CanUseConfirmed
        : model.Agent is null or { Protocol: "codex" or "acp" };

    internal static ChatPermission Create(CreateChat input, ChannelModel model, WebAccess access, Func<string?> preset)
    {
        if (!input.UseDefaultPermission || !access.Host || input.Preview || input.History != null || input.Automation != null)
            return new(input.ReadOnly);
        return preset() switch
        {
            null or "workspace-write" => new(false),
            "read-only" => new(true),
            FullAccess when SupportsFullAccess(model, access) => Confirm(access),
            FullAccess => new(true),
            _ => new(input.ReadOnly)
        };
    }

    private static ChatPermission Confirm(WebAccess access)
    {
        access.RequireWorkspace();
        return new(true, true);
    }

    internal ChatPermission Fork(ChannelModel model, WebAccess access) =>
        new(ReadOnly || Confirmed, Confirmed && access.Local && SupportsFullAccess(model, access));

    internal ChatPermission Change(ChatConfiguration input, ChannelModel model, WebAccess access, bool active)
    {
        if (!Allows(access)) throw new UnauthorizedAccessException();
        if (input.Permission == null)
        {
            if (!Confirmed || SupportsFullAccess(model, access)) return this;
            if (active) throw new InvalidOperationException("目标模型不支持保留本轮完全权限，请在本轮结束后切换。");
            return new(true);
        }
        if (active) throw new InvalidOperationException("请在当前回合结束后切换权限。");
        if (model.Agent?.Protocol == "ag-ui") throw new InvalidOperationException("外部 Agent 使用自己的权限策略。");
        return input.Permission switch
        {
            "read-only" => new(true),
            "workspace-write" => new(false),
            FullAccess when !input.ConfirmFullAccess || !SupportsFullAccess(model, access) => throw new UnauthorizedAccessException(),
            FullAccess when access.TabOnly => new(ReadOnly, Tab: access.Tab ?? throw new UnauthorizedAccessException()),
            FullAccess when access.CanUseConfirmed => new(true, true),
            FullAccess => throw new UnauthorizedAccessException(),
            _ => throw new ArgumentException("无效的工作区权限。")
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
            throw new InvalidOperationException("会话权限已更新，请核对后重新发送。");
    }
}

// The intersection belongs to the whole batch, including automatic queue
// drains. Neither the last sender nor the model's transport represents it.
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
        Jobs = FullAccess && session.Confirmed && !queued && !access.Shared;
        LocalModel = !queued && !model.Gateway && access.LocalModel && !access.WorkspaceRelay;
        var interactive = !Scheduled && access.Host;
        PersonalSkills = interactive && batch.All(p => p.LocalSkills && (!model.Gateway || p.RemoteDesktopAccess));
        RemoteDesktop = interactive && !ReadOnly && batch.All(p => p.RemoteDesktopAccess);
        Desktop = RemoteDesktop || LocalModel && batch.All(p => p.LocalOrigin);
    }
}
