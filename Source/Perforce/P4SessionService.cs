using System.Text.RegularExpressions;

namespace Heron.Perforce;

public sealed record P4TicketStatus(bool LoggedIn, string User, string Lifetime, P4FailureKind Failure, string Detail);

public sealed record P4TrustStatus(bool Trusted, bool SslCheckRequired, P4FailureKind Failure, string Detail);

public sealed record P4SessionSnapshot(P4TicketStatus Ticket, P4TrustStatus Trust);

/// <summary>
///     会话文本解释器：`login -s` / `trust -n` 的输出行是服务端信息文本（CLI stdout 与 P4.NET 的
///     InfoOutput 同源同格式），这里集中解释一次，供两个传输实现共用。
/// </summary>
internal static class P4SessionInterpreter
{
    private static readonly Regex TicketLine = new(
        @"User\s+(?<user>\S+)\s+ticket expires in\s+(?<lifetime>[^.\r\n]+)",
        RegexOptions.Compiled);

    public static P4TicketStatus InterpretTicket(bool commandSucceeded, P4FailureKind kind, string text)
    {
        if (!commandSucceeded) return new(false, "", "", kind, FirstLine(text));
        var match = TicketLine.Match(text);
        return match.Success
            ? new(true, match.Groups["user"].Value, match.Groups["lifetime"].Value.Trim(), P4FailureKind.None, FirstLine(text))
            : new(true, "", "", P4FailureKind.None, FirstLine(text));
    }

    public static P4TrustStatus InterpretTrust(bool commandSucceeded, P4FailureKind kind, string text)
    {
        if (text.Contains("Only SSL connections require trust", StringComparison.OrdinalIgnoreCase))
            return new(true, false, P4FailureKind.None, "非 SSL 连接无需信任确认");
        return commandSucceeded
            ? new(true, true, P4FailureKind.None, FirstLine(text))
            : new(false, true, kind, FirstLine(text));
    }

    private static string FirstLine(string text) => text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .FirstOrDefault() ?? "";
}

/// <summary>
///     P4 会话非交互预检：长操作前确认票据与信任状态。探测经 <see cref="IP4Transport"/> 执行，
///     不会产生交互提示，也不会修改票据/信任文件。探测失败不抛出（除调用方取消），统一返回状态
///     记录，由 <see cref="DescribeBlockingProblem"/> 决定是否拦截：仅“未登录 / 需要信任确认 / 指纹已变更”
///     这类确定性问题拦截，探测噪音不阻塞主流程。
/// </summary>
public sealed class P4SessionService(IP4Transport? transport = null, TimeSpan? timeout = null, P4CallContext? context = null)
{
    private readonly IP4Transport _transport = transport ?? P4TransportEnvironment.Default;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(15);

    public P4SessionService(IProcessRunner runner, TimeSpan? timeout = null) : this(new P4CliTransport(runner), timeout) { }

    public async Task<P4SessionSnapshot> InspectAsync(CancellationToken cancellationToken = default) =>
        new(await InspectTicketAsync(cancellationToken).ConfigureAwait(false),
            await InspectTrustAsync(cancellationToken).ConfigureAwait(false));

    public async Task<P4TicketStatus> InspectTicketAsync(CancellationToken cancellationToken = default)
    {
        try { return await ProbeAsync(token => _transport.InspectTicket(context ?? P4CallContext.ForEnvironment(), token), cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or P4Exception) { return new(false, "", "", P4FailureKind.Unknown, ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, "", "", P4FailureKind.Unknown, "P4 会话预检失败：" + ex.Message); }
    }

    public async Task<P4TrustStatus> InspectTrustAsync(CancellationToken cancellationToken = default)
    {
        try { return await ProbeAsync(token => _transport.InspectTrust(context ?? P4CallContext.ForEnvironment(), token), cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or P4Exception) { return new(false, false, P4FailureKind.Unknown, ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, false, P4FailureKind.Unknown, "P4 会话预检失败：" + ex.Message); }
    }

    private async Task<T> ProbeAsync<T>(Func<CancellationToken, Task<T>> probe, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        request.CancelAfter(_timeout);
        try
        {
            return await probe(request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new TimeoutException($"P4 会话预检超时（超过 {_timeout.TotalSeconds:0} 秒）"); }
    }

    /// <summary>会话不可用且原因确定时的拦截提示；返回空串表示可以继续（未知探测结果不阻塞）。</summary>
    public static string DescribeBlockingProblem(P4SessionSnapshot snapshot)
    {
        var problems = new List<string>();
        if (snapshot.Ticket.Failure == P4FailureKind.NotLoggedIn)
            problems.Add(P4Failure.Advice(P4FailureKind.NotLoggedIn));
        if (snapshot.Trust.Failure is P4FailureKind.TrustRequired or P4FailureKind.TrustChanged)
            problems.Add(P4Failure.Advice(snapshot.Trust.Failure));
        return problems.Count == 0 ? "" : string.Join("\n", problems);
    }

    public static string Describe(P4SessionSnapshot snapshot) =>
        $"{DescribeTicket(snapshot.Ticket)}；{DescribeTrust(snapshot.Trust)}";

    private static string DescribeTicket(P4TicketStatus ticket)
    {
        if (!ticket.LoggedIn) return $"未登录（{P4Failure.Describe(ticket.Failure)}）";
        if (string.IsNullOrWhiteSpace(ticket.User)) return "已登录";
        return string.IsNullOrWhiteSpace(ticket.Lifetime)
            ? $"已登录（{ticket.User}）"
            : $"已登录（{ticket.User}，票据 {ticket.Lifetime}）";
    }

    private static string DescribeTrust(P4TrustStatus trust) => trust.Trusted
        ? trust.SslCheckRequired ? "信任正常" : "非 SSL 连接无需信任确认"
        : $"信任异常（{P4Failure.Describe(trust.Failure)}）";
}
