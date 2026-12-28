namespace Heron.Perforce;

/// <summary>p4 失败分类：让 UI/日志把“断连、未登录、需信任、待解决冲突”等状态映射为可执行提示。</summary>
public enum P4FailureKind
{
    None,
    NotLoggedIn,
    TrustRequired,
    TrustChanged,
    ConnectionFailed,
    NeedsResolve,
    ClobberProtected,
    NotMapped,
    Unknown,
    HasShelvedFiles,
    PermissionDenied,
    HasOpenedFiles,
    HasPendingChanges
}

/// <summary>
///     依据 p4 客户端输出做保守的错误分类（best-effort）：命中已知文本才返回具体类别，否则一律
///     Unknown，绝不猜测。文本对应 p4 官方错误消息（见 p4 help login / trust / sync / resolve）。
/// </summary>
public static class P4Failure
{
    private static readonly (P4FailureKind Kind, string[] Patterns)[] OrderedRules =
    [
        (P4FailureKind.PermissionDenied, ["don't have permission", "no permission for this operation", "requires admin", "must have admin"]),
        (P4FailureKind.TrustChanged, ["identification has changed"]),
        (P4FailureKind.TrustRequired, ["is not known", "establish trust", "authenticity of"]),
        (P4FailureKind.NotLoggedIn,
            ["session has expired", "please login", "login again", "password (p4passwd) invalid", "not logged in", "must login"]),
        (P4FailureKind.ConnectionFailed,
            ["connect to server failed", "connection refused", "network error", "connection timed out", "socket error", "no route to host",
                "partner exited unexpectedly", "connection reset by peer", "forcibly closed by the remote host",
                "wsaeconnreset", "tcp receive failed", "tcp send failed"]),
        (P4FailureKind.NeedsResolve,
            ["must resolve", "could not be resolved", "unresolved", "fix problems then use 'p4 submit"]),
        (P4FailureKind.ClobberProtected, ["clobber writable", "won't clobber", "cannot clobber"]),
        (P4FailureKind.NotMapped, ["not in client view", "not under client's root"]),
        (P4FailureKind.HasShelvedFiles, ["has shelved files associated with it", "has shelved changes"]),
        (P4FailureKind.HasOpenedFiles, ["has files opened", "has opened files", "files are opened on client"]),
        (P4FailureKind.HasPendingChanges, ["has pending changes", "has pending changelists"])
    ];

    public static P4FailureKind Classify(ProcessResult result) =>
        Classify(result.ExitCode, result.StandardOutput, result.StandardError);

    public static P4FailureKind Classify(int exitCode, string standardOutput, string standardError)
    {
        if (exitCode == 0) return P4FailureKind.None;
        var text = standardError + "\n" + standardOutput;
        foreach (var (kind, patterns) in OrderedRules)
        foreach (var pattern in patterns)
            if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return kind;
        return P4FailureKind.Unknown;
    }

    // A sync can fail for several files. Only downgrade writable protection when every error is known.
    internal static bool IsOnlyClobberProtected(string errors)
    {
        var lines = errors.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 && lines.All(line => Classify(1, "", line) == P4FailureKind.ClobberProtected);
    }

    public static string Describe(P4FailureKind kind) => kind switch
    {
        P4FailureKind.None => "成功",
        P4FailureKind.NotLoggedIn => "未登录或票据过期",
        P4FailureKind.TrustRequired => "服务器指纹未受信任",
        P4FailureKind.TrustChanged => "服务器指纹已变更",
        P4FailureKind.ConnectionFailed => "无法连接服务器",
        P4FailureKind.NeedsResolve => "存在待解决冲突",
        P4FailureKind.ClobberProtected => "可写文件受覆盖保护",
        P4FailureKind.NotMapped => "路径未映射",
        P4FailureKind.HasShelvedFiles => "CL 仍有关联的 shelved 内容",
        P4FailureKind.PermissionDenied => "P4 权限不足",
        P4FailureKind.HasOpenedFiles => "Workspace 仍有 opened 文件",
        P4FailureKind.HasPendingChanges => "Workspace 仍有 pending CL",
        _ => "未知错误"
    };

    public static string Advice(P4FailureKind kind) => kind switch
    {
        P4FailureKind.NotLoggedIn => "请在 P4V 中重新登录（或运行 p4 login 输入密码）后重试。",
        P4FailureKind.TrustRequired => "请核对服务器指纹后执行 p4 trust（或由管理员提供 p4 trust -i <指纹>）；程序不会自动接受。",
        P4FailureKind.TrustChanged => "这可能是安全事件：请联系 P4 管理员核对新指纹后再处理；程序不会自动接受。",
        P4FailureKind.ConnectionFailed => "请检查网络/VPN 与 P4PORT 配置后重试。",
        P4FailureKind.NeedsResolve => "请先用 p4 resolve 解决冲突；提交被中断时按提示用 p4 submit -c <编号> 恢复。",
        P4FailureKind.ClobberProtected => "识别到文件覆盖冲突，推荐开启P4 Clobber",
        P4FailureKind.NotMapped => "请在 P4V 中修复 Workspace 映射。",
        P4FailureKind.HasShelvedFiles => "请在 P4V 中打开对应 Workspace，处理 opened 文件、删除 shelved 内容及空的 pending CL 后重试。普通用户无法管理员强删；若空 shelf 关联仍无法清除，请联系 P4 管理员。",
        P4FailureKind.PermissionDenied => "请联系 P4 管理员处理；Windows 管理员身份不代表具备 P4 admin 权限。",
        P4FailureKind.HasOpenedFiles => "请在 P4V 中打开对应 Workspace，处理 opened 文件（需要保留的修改先转移或备份，再 Revert），清理 shelved 内容和空的 pending CL 后重试。非 P4 管理员无法强制删除其他人的内容。",
        P4FailureKind.HasPendingChanges => "请在 P4V 中打开对应 Workspace，处理 pending CL 中的 opened 文件，删除 shelved 内容及空的 pending CL 后重试；无权清理的内容请联系 CL 所属人或 P4 管理员。",
        _ => "请查看输出详情。"
    };
}
