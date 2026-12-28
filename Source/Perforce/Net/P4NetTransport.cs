using Heron.Perforce;
using Microsoft.Extensions.Logging;
using Perforce.P4;
using PerforceException = Perforce.P4.P4Exception;

namespace Heron.Perforce.Net;

/// <summary>
///     P4.NET 传输：命令形状与 <c>P4CliTransport</c> 一致，但由 Perforce 官方 SDK 执行，
///     结果取自结构化 <see cref="P4CommandResult.TaggedOutput"/> / <see cref="P4CommandResult.InfoOutput"/>，
///     不再拼接命令行、不再解析 stdout 文本（进度回执仍按 SDK 的信息行原样透出）。
///     同一显式 (port, user, client) 复用连接；环境身份未解析时保留工作目录边界。
/// </summary>
/// <remarks>
///     并发与取消：最多五个会话，空闲 LRU 淘汰；会话内命令在专用线程上串行执行
///     （P4.NET 连接有线程归属，不可跨线程并发使用）；命令 id 在发起前由会话分配，取消令牌会在
///     命令边界生效并尽力中断在途命令。
///     连接：<see cref="P4Server"/> 在构造时即建立连接并快照连接信息，因此会话创建可能因连不上而失败，
///     这类失败按命令级失败分类返回。
///     同步重连：CLI 侧由 p4 客户端的 -rN/-vnet.maxwait 在传输层自动重连续传；SDK 路径没有等价
///     全局选项，改为在命令边界重连并重发幂等的 sync（见 <see cref="SyncRetryCount"/>）。
///     仍需真实服务器验收（见 Docs/modules/p4-graph.md）：身份/信任交互的拒绝路径；
///     错误码细分（当前仍按服务端文本分类）。发布体积、第三方许可与服务端依赖隔离见
///     THIRD-PARTY-NOTICES.md。
/// </remarks>
public sealed partial class P4NetTransport : IP4Transport
{
    /// <summary>命令卡死护栏，不是网络读写超时；长同步不应被它打断。</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>sync 连接失败后的命令级重试次数，对齐 CLI 侧 P4ProcessRunner.SyncRetryCount。</summary>
    public int SyncRetryCount { get; init; } = 3;

    private readonly P4NetSessionPool<P4NetSession> _sessions;
    private readonly ILogger<P4NetTransport>? _logger;

    public P4NetTransport(ILogger<P4NetTransport>? logger = null)
    {
        _logger = logger;
        _sessions = new(_ => P4NetSession.Open(CommandTimeout));
    }

    private ILogger<P4NetTransport> Logger => _logger ?? P4Logging.CreateLogger<P4NetTransport>();

    public void Dispose()
    {
        _sessions.Dispose();
    }

    public Task<P4Query<string>> ReadSetting(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(P4Query<string>.Ok(P4Server.Get(name) ?? ""));
    }
    public Task<P4Outcome> SetDefaultClient(string client, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        P4Server.Set("P4CLIENT", client);
        _sessions.Visit((context, session) =>
        {
            if (string.IsNullOrEmpty(context.Client)) session.Invalidate();
        });
        return Task.FromResult(P4Outcome.Ok);
    }
    // ---- 会话与身份 ----

    public async Task<P4TicketStatus> InspectTicket(P4CallContext context, CancellationToken token)
    {
        var run = await RunAsync(context, "login", ["-s"], token).ConfigureAwait(false);
        return P4SessionInterpreter.InterpretTicket(run.Success, run.Kind, Detail(run));
    }

    public async Task<P4TrustStatus> InspectTrust(P4CallContext context, CancellationToken token)
    {
        var run = await RunAsync(context, "trust", ["-n"], token).ConfigureAwait(false);
        return P4SessionInterpreter.InterpretTrust(run.Success, run.Kind, Detail(run));
    }

    public async Task<P4Query<P4ServerFacts>> GetServerFacts(P4CallContext context, CancellationToken token)
    {
        var run = await RunAsync(context, "info", [], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<P4ServerFacts>.Fail(run.Kind, run.Detail);
        var record = run.Tagged.FirstOrDefault() ?? new TaggedObject();
        return P4Query<P4ServerFacts>.Ok(new(
            Value(record, "userName"), Value(record, "clientName"), Value(record, "clientHost"),
            Value(record, "serverAddress"), Value(record, "proxyAddress"), Value(record, "clientRoot"), Value(record, "clientStream")));
    }

    // ---- 查询 ----

    public async Task<P4Query<IReadOnlyList<P4Mapping>>> Where(P4CallContext context, IReadOnlyList<string> fileSpecs,
        CancellationToken token)
    {
        var run = await RunAsync(context, "where", fileSpecs, token).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyList<P4Mapping>>.Fail(run.Kind, run.Detail);
        var mappings = run.Tagged
            .Select(record => new P4Mapping(
                Value(record, "depotFile"),
                Value(record, "clientFile"),
                Value(record, "path"),
                record.ContainsKey("unmap") || Value(record, "path").StartsWith('-')))
            .ToArray();
        return P4Query<IReadOnlyList<P4Mapping>>.Ok(mappings);
    }

    public Task<P4Query<IReadOnlyList<string>>> Files(P4CallContext context, string fileSpec, int maxResults,
        CancellationToken token) =>
        ReadFilePathsAsync(context, "files", ["-e", "-m", maxResults.ToString(), fileSpec], token, false, "depotFile");

    public Task<P4Query<IReadOnlyList<string>>> LiveClientFiles(P4CallContext context,
        IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        RetryQueryAsync(context, token, () => QueryLiveClientFilesAsync(context, fileSpecs, token));

    private async Task<P4Query<IReadOnlyList<string>>> QueryLiveClientFilesAsync(P4CallContext context,
        IReadOnlyList<string> fileSpecs, CancellationToken token)
    {
        if (fileSpecs.Count == 0) return P4Query<IReadOnlyList<string>>.Ok([]);
        // A mixed batch can return valid tagged records and diagnostics for paths
        // outside the view. Retain those records even if the command reports failure.
        var files = new List<string>();
        var run = await RunAsync(context, "fstat",
            ["-Op", "-T", "clientFile,isMapped,headAction", .. fileSpecs], token, onTagged: record =>
            {
                if (record.ContainsKey("isMapped") && Value(record, "headAction") is not ("" or "delete" or "move/delete" or "purge" or "archive"))
                    files.Add(Value(record, "clientFile"));
            }).ConfigureAwait(false);
        return CompleteLiveFileQuery(run, files);
    }

    internal static P4Query<IReadOnlyList<string>> CompleteLiveFileQuery(P4NetRun run, IReadOnlyList<string> files)
    {
        if (!run.Success)
        {
            var diagnostics = P4NetRun.Split(run.Detail);
            if (diagnostics.Count == 0 || diagnostics.Any(line =>
                !line.EndsWith(" - file(s) not in client view.", StringComparison.OrdinalIgnoreCase) &&
                !line.EndsWith(" - no such file(s).", StringComparison.OrdinalIgnoreCase)))
                return P4Query<IReadOnlyList<string>>.Fail(run.Kind, run.Detail);
        }
        return P4Query<IReadOnlyList<string>>.Ok(files.ToArray());
    }

    public Task<P4Query<IReadOnlyList<string>>> Dirs(P4CallContext context, string dirSpec, CancellationToken token,
        bool clientMappedOnly = true) =>
        RetryQueryAsync(context, token, () =>
            ReadFilePathsAsync(context, "dirs", clientMappedOnly ? ["-C", dirSpec] : [dirSpec], token, true, "dir"));

    public Task<P4Query<P4SyncEstimate>> PreviewSync(P4CallContext context, string fileSpec, CancellationToken token) =>
        PreviewSyncCore(context, [fileSpec], token, requireExistingFiles: false);

    public Task<P4Query<P4SyncEstimate>> PreviewSyncBatch(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        PreviewSyncCore(context, fileSpecs, token, requireExistingFiles: true);

    private Task<P4Query<P4SyncEstimate>> PreviewSyncCore(P4CallContext context, IReadOnlyList<string> fileSpecs,
        CancellationToken token, bool requireExistingFiles)
    {
        if (fileSpecs.Count == 0 || fileSpecs.Any(spec => string.IsNullOrWhiteSpace(spec) || spec.StartsWith('-')))
            throw new ArgumentException("同步预估必须明确指定文件范围。", nameof(fileSpecs));
        return RetryQueryAsync(context, token, async () =>
        {
            // A queued sync can outlive the connection used during discovery.
            // Discard the failed attempt's partial stream before repeating sync -n.
            var preview = new P4SyncPreviewAccumulator();
            var run = await RunAsync(context, "sync", ["-n", .. fileSpecs], token,
                onTagged: record => preview.Accept(record), captureResults: false, requireExistingFiles: requireExistingFiles).ConfigureAwait(false);
            if (run.Success)
                return P4Query<P4SyncEstimate>.Ok(new(preview.ResolvedFileCount, preview.ResolvedTotalBytes, preview.FileSizes));
            return P4Query<P4SyncEstimate>.Fail(run.Kind, run.Detail);
        });
    }

    public Task<P4Query<IReadOnlyList<string>>> SyncPreview(P4CallContext context, string fileSpec,
        CancellationToken token) =>
        ReadFilePathsAsync(context, "sync", ["-n", fileSpec], token, true, "depotFile", "clientFile");

    public Task<P4Query<IReadOnlyList<string>>> OpenedFiles(P4CallContext context, string? fileSpec,
        CancellationToken token) =>
        ReadFilePathsAsync(context, "opened", fileSpec is null ? [] : [fileSpec], token, false, "depotFile");

    public async Task<P4Query<IReadOnlyList<P4OpenedEntry>>> OpenedEntries(P4CallContext context, string? fileSpec,
        CancellationToken token)
    {
        var run = await RunAsync(context, "opened", fileSpec is null ? [] : [fileSpec], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyList<P4OpenedEntry>>.Fail(run.Kind, run.Detail);
        var entries = run.Tagged
            .Where(record => Value(record, "depotFile").Length > 0)
            .Select(record => new P4OpenedEntry(
                Value(record, "depotFile"),
                Value(record, "clientFile"),
                Value(record, "change"),
                Value(record, "action"),
                int.TryParse(Value(record, "haveRev"), out var have) ? have
                    : int.TryParse(Value(record, "rev"), out var rev) ? rev : 0,
                Value(record, "type"),
                Value(record, "user")))
            .ToArray();
        return P4Query<IReadOnlyList<P4OpenedEntry>>.Ok(entries);
    }

    public async Task<P4Query<IReadOnlyList<P4OpenedRevision>>> OpenedRevisions(
        P4CallContext context, string fileSpec, CancellationToken token)
    {
        var revisions = new List<P4OpenedRevision>();
        P4Query<P4OpenedRevision>? invalid = null;
        var run = await RunAsync(context, "fstat",
            ["-Ro", "-T", "depotFile,haveRev,headRev,headType,headAction,action", fileSpec], token, onTagged: record =>
            {
                if (invalid != null) return;
                var parsed = P4OpenedRevisionRecords.ParseRecord(record);
                if (parsed.Success) revisions.Add(parsed.Value);
                else { invalid = parsed; revisions.Clear(); }
            }, captureResults: false).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyList<P4OpenedRevision>>.Fail(run.Kind, run.Detail);
        return invalid != null ? P4Query<IReadOnlyList<P4OpenedRevision>>.Fail(invalid.Kind, invalid.Detail)
            : P4Query<IReadOnlyList<P4OpenedRevision>>.Ok(revisions.ToArray());
    }

    public Task<P4Query<IReadOnlyList<string>>> Diff(P4CallContext context, string fileSpec, P4DiffMode mode,
        CancellationToken token) =>
        ReadFilePathsAsync(context, "diff", [mode == P4DiffMode.Edited ? "-se" : "-sd", fileSpec], token,
            true, "clientFile", "depotFile");

    public Task<P4Query<IReadOnlyList<string>>> ReconcilePreview(P4CallContext context, string fileSpec,
        CancellationToken token) =>
        ReadFilePathsAsync(context, "reconcile", ["-n", "-a", fileSpec], token, true, "clientFile", "depotFile");

    public Task<P4Query<IReadOnlyList<string>>> ResolvePreview(P4CallContext context, IReadOnlyList<string> fileSpecs,
        CancellationToken token) =>
        ReadFilePathsAsync(context, "resolve", ["-n", .. fileSpecs], token, true, "clientFile", "fromFile", "toFile");

    public async Task<P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>> Streams(P4CallContext context,
        string path, CancellationToken token)
    {
        var run = await RunAsync(context, "streams", [path], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>.Fail(run.Kind, run.Detail);
        return P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>.Ok(
            run.Tagged.Cast<IReadOnlyDictionary<string, string>>().ToArray());
    }

    public async Task<P4Query<IReadOnlyDictionary<string, string>>> ReadStreamSpec(
        P4CallContext context, string stream, CancellationToken token)
    {
        var run = await RunAsync(context, "stream", ["-o", stream], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyDictionary<string, string>>.Fail(run.Kind, run.Detail);
        return P4Query<IReadOnlyDictionary<string, string>>.Ok(run.Tagged.FirstOrDefault() ?? new TaggedObject());
    }

    // ---- changelist ----

    public async Task<P4Query<IReadOnlyList<P4ChangeSummary>>> Changes(P4CallContext context, string status,
        IReadOnlyList<string> fileSpecs, int? maxResults, CancellationToken token, string? clientFilter = null,
        bool longDescription = false)
    {
        var arguments = new List<string> { "-s", status };
        if (longDescription) arguments.Add("-l");
        if (clientFilter is not null) arguments.AddRange(["-c", clientFilter]);
        if (maxResults is { } limit) arguments.AddRange(["-m", limit.ToString()]);
        arguments.AddRange(fileSpecs);
        var run = await RunAsync(context, "changes", arguments, token).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyList<P4ChangeSummary>>.Fail(run.Kind, run.Detail);
        return P4Query<IReadOnlyList<P4ChangeSummary>>.Ok(run.Tagged
            .Where(record => record.ContainsKey("change"))
            .Select(record => new P4ChangeSummary(
                long.TryParse(Value(record, "change"), out var change) ? change : 0,
                long.TryParse(Value(record, "time"), out var seconds)
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                    : DateTimeOffset.MinValue,
                Value(record, "user"),
                Value(record, "desc").Trim()))
            .ToArray());
    }

    public async Task<P4Query<P4DescribeSummary>> Describe(P4CallContext context, long change, CancellationToken token)
    {
        var run = await RunAsync(context, "describe", ["-s", change.ToString()], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<P4DescribeSummary>.Fail(run.Kind, run.Detail);
        var record = run.Tagged.FirstOrDefault() ?? new TaggedObject();
        var files = new List<P4DescribeFile>();
        for (var index = 0; record.TryGetValue($"depotFile{index}", out var depotFile); index++)
        {
            if (!int.TryParse(Value(record, $"rev{index}"), out var revision))
                return P4Query<P4DescribeSummary>.Fail(P4FailureKind.Unknown, $"无法读取 {depotFile} 在提交中的 revision");
            files.Add(new(depotFile, revision, Value(record, $"action{index}")));
        }
        return P4Query<P4DescribeSummary>.Ok(new(change, files));
    }

    // ---- 变更操作 ----

    public async Task<P4Outcome> Sync(P4SyncRequest request, CancellationToken token)
    {
        if (request.RequireExistingFiles && request.FileSpecs.Count == 0)
            throw new ArgumentException("文件清单不能为空。", nameof(request));
        var arguments = new List<string>();
        if (request.Mode == P4SyncMode.Safe) arguments.Add("-s");
        else if (request.Mode == P4SyncMode.Force) arguments.Add("-f");
        else if (request.Mode == P4SyncMode.Quiet) arguments.Add("-q");
        if (request.ParallelThreads is >= 0) arguments.Add($"--parallel=threads={ (request.ParallelThreads == 1 ? 0 : request.ParallelThreads) }");
        arguments.AddRange(request.FileSpecs);
        for (var attempt = 0; ; attempt++)
        {
            var run = await RunAsync(request.Context, "sync", arguments, token, request.OnInfoLine, record =>
            {
                var path = Value(record, "depotFile");
                if (path.Length == 0) return;
                request.OnInfoLine?.Invoke(path + " - " + Value(record, "action"));
                request.OnFileCompleted?.Invoke(path);
            }, captureResults: false, requireExistingFiles: request.RequireExistingFiles).ConfigureAwait(false);
            var outcome = Outcome(run);
            if (outcome.Kind == P4FailureKind.ClobberProtected && !P4Failure.IsOnlyClobberProtected(run.Detail))
                outcome = outcome with { Kind = P4FailureKind.Unknown };
            if (outcome.Success || outcome.Kind != P4FailureKind.ConnectionFailed || attempt >= SyncRetryCount)
                return outcome;
            // The CLI client reconnects mid-transfer for -rN; the SDK has no equivalent global option,
            // so reconnect and re-issue this idempotent sync at the command boundary instead.
            await ReconnectAfterFailureAsync(request.Context, attempt, token).ConfigureAwait(false);
        }
    }

    private async Task<P4Query<T>> RetryQueryAsync<T>(P4CallContext context, CancellationToken token,
        Func<Task<P4Query<T>>> query)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await query().ConfigureAwait(false);
            if (result.Success || result.Kind != P4FailureKind.ConnectionFailed || attempt >= SyncRetryCount)
                return result;
            await ReconnectAfterFailureAsync(context, attempt, token).ConfigureAwait(false);
        }
    }

    private async Task ReconnectAfterFailureAsync(P4CallContext context, int attempt, CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt + 1))), token).ConfigureAwait(false);
        await ReconnectAsync(context, token).ConfigureAwait(false);
    }

    public async Task<P4Outcome> RevertBuildCleanup(P4CallContext context, string fileSpec, CancellationToken token)
    {
        var run = await RunAsync(context, "revert", ["-w", "-c", "default", fileSpec], token).ConfigureAwait(false);
        return Outcome(run);
    }

    public async Task<P4Outcome> RevertMetadataOnly(P4CallContext context, string? changeList, string fileSpec,
        CancellationToken token)
    {
        var arguments = new List<string> { "-k" };
        if (changeList is { } change) arguments.AddRange(["-c", change]);
        arguments.Add(fileSpec);
        var run = await RunAsync(context, "revert", arguments, token).ConfigureAwait(false);
        return Outcome(run);
    }

    public async Task<P4Outcome> ResolveAuto(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token)
    {
        var run = await RunAsync(context, "resolve", ["-am", .. fileSpecs], token).ConfigureAwait(false);
        return Outcome(run);
    }

    // ---- 工作区 ----

    public Task<P4Query<IReadOnlyList<P4ClientRecord>>> Clients(P4CallContext context, string? exactName,
        int? maxResults, CancellationToken token) => QueryClientsAsync(context, exactName, maxResults, null, token);

    public Task<P4Query<IReadOnlyList<P4ClientRecord>>> ClientsOwnedBy(P4CallContext context, string owner,
        string? nameFilter, CancellationToken token) => QueryClientsAsync(context, nameFilter, null, owner, token);

    private async Task<P4Query<IReadOnlyList<P4ClientRecord>>> QueryClientsAsync(P4CallContext context, string? exactName,
        int? maxResults, string? owner, CancellationToken token)
    {
        var arguments = new List<string>();
        if (owner is not null) arguments.AddRange(["-u", owner]);
        if (exactName is { } name) arguments.AddRange(["-e", name]);
        if (maxResults is { } limit) arguments.AddRange(["-m", limit.ToString()]);
        var run = await RunAsync(context, "clients", arguments, token).ConfigureAwait(false);
        if (!run.Success) return P4Query<IReadOnlyList<P4ClientRecord>>.Fail(run.Kind, run.Detail);
        return P4Query<IReadOnlyList<P4ClientRecord>>.Ok(run.Tagged
            .Where(record => Value(record, "client").Length > 0)
            .Select(record => new P4ClientRecord(
                Value(record, "client"), Value(record, "Host"), Value(record, "Owner"),
                Value(record, "Root"), Value(record, "Stream")))
            .ToArray());
    }

    public async Task<P4Query<P4ClientSpecRecord>> ReadClientSpec(P4CallContext context, string client,
        CancellationToken token)
    {
        // target client 而非当前上下文 client 的 spec：为它单开一个同 client 的上下文，复用同一连接管理。
        var target = context with { Client = client };
        var run = await RunAsync(target, "client", ["-o"], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<P4ClientSpecRecord>.Fail(run.Kind, run.Detail);
        var spec = run.Tagged.FirstOrDefault() ?? new TaggedObject();
        return P4Query<P4ClientSpecRecord>.Ok(new P4ClientSpecRecord(client, spec));
    }

    public async Task<P4Outcome> CreateClient(P4CallContext context, string specForm, CancellationToken token)
    {
        var session = await WithSessionAsync(context, token, session => session.CreateClientAsync(context, specForm, token))
            .ConfigureAwait(false);
        return Outcome(session);
    }

    public async Task<P4Query<string>> GetMaxProtection(P4CallContext context, CancellationToken token)
    {
        var run = await RunAsync(context, "protects", ["-m"], token).ConfigureAwait(false);
        if (!run.Success) return P4Query<string>.Fail(run.Kind, run.Detail);
        var record = run.Tagged.FirstOrDefault();
        return P4Query<string>.Ok(record is null ? "" : Value(record, "permMax"));
    }

    public async Task<P4Outcome> DeleteClient(P4CallContext context, string client, CancellationToken token, bool force = false,
        bool dropShelves = false)
    {
        var arguments = new List<string> { "-d" };
        if (force) arguments.Add("-f");
        if (dropShelves && force) arguments.Add("-Fd");
        arguments.Add(client);
        var run = await RunAsync(context, "client", arguments, token).ConfigureAwait(false);
        return Outcome(run);
    }

    public async Task<P4Outcome> DeleteShelves(P4CallContext context, long change, CancellationToken token, bool force = false)
    {
        var id = change.ToString();
        var run = await RunAsync(context, "shelve", force ? ["-d", "-f", "-c", id] : ["-d", "-c", id], token).ConfigureAwait(false);
        return Outcome(run);
    }

    public async Task<P4Outcome> DeleteChange(P4CallContext context, long change, CancellationToken token, bool force = false)
    {
        var id = change.ToString();
        var run = await RunAsync(context, "change", force ? ["-d", "-f", id] : ["-d", id], token).ConfigureAwait(false);
        return Outcome(run);
    }

    // ---- 执行 ----

    private Task<P4NetRun> RunAsync(P4CallContext context, string command, IReadOnlyList<string> arguments,
        CancellationToken token, Action<string>? onInfo = null, Action<TaggedObject>? onTagged = null, bool captureResults = true,
        bool requireExistingFiles = false) =>
        WithSessionAsync(context, token, session => session.RunAsync(context, command, arguments, onInfo, token,
            onTagged: onTagged, captureResults: captureResults, requireExistingFiles: requireExistingFiles));

    private async Task<P4Query<IReadOnlyList<string>>> ReadFilePathsAsync(P4CallContext context, string command,
        IReadOnlyList<string> arguments, CancellationToken token, bool distinct, params string[] keys)
    {
        var paths = new List<string>();
        var seen = distinct ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var run = await RunAsync(context, command, arguments, token, onTagged: record =>
        {
            foreach (var key in keys)
            {
                var path = Value(record, key);
                if (path.Length == 0) continue;
                if (seen == null || seen.Add(path)) paths.Add(path);
                break;
            }
        }, captureResults: false).ConfigureAwait(false);
        return run.Success ? P4Query<IReadOnlyList<string>>.Ok(paths.ToArray())
            : P4Query<IReadOnlyList<string>>.Fail(run.Kind, run.Detail);
    }

    private async Task<P4NetRun> WithSessionAsync(P4CallContext context, CancellationToken token,
        Func<P4NetSession, Task<P4NetRun>> operation)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // Native dependency failures remain implementation errors, not connection outcomes.
            using var lease = await _sessions.AcquireAsync(context, token).ConfigureAwait(false);
            return await operation(lease.Session).ConfigureAwait(false);
        }
        catch (PerforceException ex)
        {
            // SDK 级失败（含构造时建连失败）是命令级失败，分类返回。
            return Failure(ex.Message);
        }
    }

    private async Task ReconnectAsync(P4CallContext context, CancellationToken token)
    {
        try
        {
            await WithSessionAsync(context, token, session => session.ReconnectAsync(token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PerforceException)
        {
            // A failed reconnect is not fatal: the retried command reports the connection state itself.
        }
    }

    private static P4NetRun Failure(string message) =>
        P4NetRun.Fail(P4Failure.Classify(1, "", message), message, []);

    private static string Detail(P4NetRun run) =>
        run.Success ? string.Join("\n", run.Info) : run.Detail;

    private static string Value(TaggedObject record, string key) => record.TryGetValue(key, out var value) ? value : "";

    private static P4Outcome Outcome(P4NetRun run) =>
        run.Success ? P4Outcome.Ok with { InfoLines = run.Info } : P4Outcome.Fail(run.Kind, run.Detail, run.Info);
}
