namespace Heron.Perforce;

/// <summary>
///     CLI 传输：用 p4.exe 实现 <see cref="IP4Transport"/>。所有文本解析（tagged 记录、同步输出、
///     会话探测）都收敛在这一个实现里；节点与服务只消费结构化结果。命令形状与既有实现逐条一致，
///     使脚本化 runner 的既有测试无需改动即可继续约束行为。
/// </summary>
public sealed class P4CliTransport : IP4Transport
{
    private static readonly ProcessOutputCapture Capture = ProcessOutputCapture.Tail(1024 * 1024);
    private readonly IProcessRunner _runner;
    private readonly bool _ownsRunner;

    public P4CliTransport(IProcessRunner? runner = null)
    {
        _ownsRunner = runner is null;
        _runner = runner ?? new P4ProcessRunner();
    }

    public void Dispose()
    {
        if (_ownsRunner && _runner is IDisposable disposable) disposable.Dispose();
    }

    public async Task<string> RepairEnvironment(string user, string port, string client, string root,
        IReadOnlyList<string> directories, CancellationToken token, bool setDefault = true)
    {
        // Local environment repair is shared with the SDK transport; subsequent commands still use CLI.
        using var repair = new Net.P4NetTransport();
        return await repair.RepairEnvironment(user, port, client, root, directories, token, setDefault).ConfigureAwait(false);
    }

    public async Task<P4Query<string>> ReadSetting(string name, CancellationToken token)
    {
        var result = await Run(P4CallContext.ForEnvironment(), ["set", "-q", name], token);
        if (result.ExitCode != 0) return P4Query<string>.Fail(P4Failure.Classify(result), FirstError(result));
        var line = Lines(result).FirstOrDefault(line => line.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
        var value = line is null ? "" : line[(name.Length + 1)..];
        var source = value.LastIndexOf(" (", StringComparison.Ordinal);
        return P4Query<string>.Ok(source > 0 ? value[..source] : value);
    }
    public async Task<P4Outcome> SetDefaultClient(string client, CancellationToken token) =>
        Outcome(await Run(P4CallContext.ForEnvironment(), ["set", "P4CLIENT=" + client], token));

    // ---- 会话与身份 ----

    public async Task<P4TicketStatus> InspectTicket(P4CallContext context, CancellationToken token)
    {
        var result = await Run(context, ["login", "-s"], token).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return P4SessionInterpreter.InterpretTicket(false, P4Failure.Classify(result), Combine(result));
        return P4SessionInterpreter.InterpretTicket(true, P4FailureKind.None, Combine(result));
    }

    public async Task<P4TrustStatus> InspectTrust(P4CallContext context, CancellationToken token)
    {
        var result = await Run(context, ["trust", "-n"], token).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return P4SessionInterpreter.InterpretTrust(false, P4Failure.Classify(result), Combine(result));
        return P4SessionInterpreter.InterpretTrust(true, P4FailureKind.None, Combine(result));
    }

    public async Task<P4Query<P4ServerFacts>> GetServerFacts(P4CallContext context, CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "info"], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<P4ServerFacts>.Fail(P4Failure.Classify(result), FirstError(result));
        var record = P4CliRecords.Parse(result.StandardOutput).FirstOrDefault() ?? [];
        return P4Query<P4ServerFacts>.Ok(new(
            P4CliRecords.Value(record, "userName"),
            P4CliRecords.Value(record, "clientName"),
            P4CliRecords.Value(record, "clientHost"),
            P4CliRecords.Value(record, "serverAddress"),
            P4CliRecords.Value(record, "proxyAddress"), P4CliRecords.Value(record, "clientRoot"), P4CliRecords.Value(record, "clientStream")));
    }

    // ---- 查询 ----

    public async Task<P4Query<IReadOnlyList<P4Mapping>>> Where(P4CallContext context, IReadOnlyList<string> fileSpecs,
        CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "where", .. fileSpecs], token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<P4Mapping>>.Fail(P4Failure.Classify(result), FirstError(result));
        var mappings = P4CliRecords.Parse(result.StandardOutput)
            .Select(record => new P4Mapping(
                P4CliRecords.Value(record, "depotFile"),
                P4CliRecords.Value(record, "clientFile"),
                P4CliRecords.Value(record, "path"),
                record.ContainsKey("unmap") || P4CliRecords.Value(record, "path").StartsWith('-')))
            .ToArray();
        return P4Query<IReadOnlyList<P4Mapping>>.Ok(mappings);
    }

    public async Task<P4Query<IReadOnlyList<string>>> Files(P4CallContext context, string fileSpec, int maxResults,
        CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "files", "-e", "-m", maxResults.ToString(), fileSpec], token)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        var files = P4CliRecords.Parse(result.StandardOutput)
            .Where(record => !string.IsNullOrWhiteSpace(P4CliRecords.Value(record, "depotFile")))
            .Select(record => P4CliRecords.Value(record, "depotFile"))
            .ToArray();
        return P4Query<IReadOnlyList<string>>.Ok(files);
    }

    public async Task<P4Query<IReadOnlyList<string>>> Dirs(P4CallContext context, string dirSpec, CancellationToken token,
        bool clientMappedOnly = true)
    {
        IReadOnlyList<string> arguments = clientMappedOnly ? ["-ztag", "dirs", "-C", dirSpec] : ["-ztag", "dirs", dirSpec];
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        var dirs = P4CliRecords.Parse(result.StandardOutput)
            .Select(record => P4CliRecords.Value(record, "dir"))
            .Where(dir => !string.IsNullOrWhiteSpace(dir))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return P4Query<IReadOnlyList<string>>.Ok(dirs);
    }

    public async Task<P4Query<P4SyncEstimate>> PreviewSync(P4CallContext context, string fileSpec, CancellationToken token)
    {
        var preview = new P4SyncPreviewAccumulator();
        var result = await Run(context, ["-ztag", "sync", "-n", fileSpec], token, preview.Accept, Capture)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<P4SyncEstimate>.Fail(P4Failure.Classify(result), FirstError(result));
        if (preview.ResolvedFileCount == 0)
            foreach (var line in Lines(result)) preview.Accept(line);
        return P4Query<P4SyncEstimate>.Ok(new(preview.ResolvedFileCount, preview.ResolvedTotalBytes, preview.FileSizes));
    }

    public async Task<P4Query<IReadOnlyList<string>>> SyncPreview(P4CallContext context, string fileSpec, CancellationToken token)
    {
        var result = await Run(context, ["sync", "-n", fileSpec], token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        return P4Query<IReadOnlyList<string>>.Ok(Lines(result, "file(s) up-to-date"));
    }

    public async Task<P4Query<IReadOnlyList<string>>> OpenedFiles(P4CallContext context, string? fileSpec,
        CancellationToken token)
    {
        IReadOnlyList<string> arguments = fileSpec is null ? ["-ztag", "opened"] : ["-ztag", "opened", fileSpec];
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        // "file(s) not opened" is an empty result, not a failure.
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        var opened = P4CliRecords.Parse(result.StandardOutput)
            .Where(record => !string.IsNullOrWhiteSpace(P4CliRecords.Value(record, "depotFile")))
            .Select(record => P4CliRecords.Value(record, "depotFile"))
            .ToArray();
        return P4Query<IReadOnlyList<string>>.Ok(opened);
    }

    public async Task<P4Query<IReadOnlyList<P4OpenedEntry>>> OpenedEntries(P4CallContext context, string? fileSpec,
        CancellationToken token)
    {
        IReadOnlyList<string> arguments = fileSpec is null ? ["-ztag", "opened"] : ["-ztag", "opened", fileSpec];
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<P4OpenedEntry>>.Fail(P4Failure.Classify(result), FirstError(result));
        var entries = P4CliRecords.Parse(result.StandardOutput)
            .Where(record => !string.IsNullOrWhiteSpace(P4CliRecords.Value(record, "depotFile")))
            .Select(record => new P4OpenedEntry(
                P4CliRecords.Value(record, "depotFile"),
                P4CliRecords.Value(record, "clientFile"),
                P4CliRecords.Value(record, "change"),
                P4CliRecords.Value(record, "action"),
                int.TryParse(P4CliRecords.Value(record, "haveRev"), out var have) ? have
                    : int.TryParse(P4CliRecords.Value(record, "rev"), out var rev) ? rev : 0,
                P4CliRecords.Value(record, "type"),
                P4CliRecords.Value(record, "user")))
            .ToArray();
        return P4Query<IReadOnlyList<P4OpenedEntry>>.Ok(entries);
    }

    public async Task<P4Query<IReadOnlyList<P4OpenedRevision>>> OpenedRevisions(
        P4CallContext context, string fileSpec, CancellationToken token)
    {
        var result = await Run(context,
            ["-ztag", "fstat", "-Ro", "-T", "depotFile,haveRev,headRev,headType,headAction,action", fileSpec], token)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<P4OpenedRevision>>.Fail(P4Failure.Classify(result), FirstError(result));
        return P4OpenedRevisionRecords.Parse(P4CliRecords.Parse(result.StandardOutput));
    }

    public async Task<P4Query<IReadOnlyList<string>>> Diff(P4CallContext context, string fileSpec, P4DiffMode mode,
        CancellationToken token)
    {
        var flag = mode == P4DiffMode.Edited ? "-se" : "-sd";
        var result = await Run(context, ["diff", flag, fileSpec], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        return P4Query<IReadOnlyList<string>>.Ok(Lines(result));
    }

    public async Task<P4Query<IReadOnlyList<string>>> ReconcilePreview(P4CallContext context, string fileSpec,
        CancellationToken token)
    {
        var result = await Run(context, ["reconcile", "-n", "-a", fileSpec], token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        // Same shape as resolve: "<spec> - no file(s) to reconcile." is a benign empty result, not a candidate file.
        return P4Query<IReadOnlyList<string>>.Ok(Lines(result).Where(line => !P4ProtocolTolerance.IsBenign(line)).ToArray());
    }

    public async Task<P4Query<IReadOnlyList<string>>> ResolvePreview(P4CallContext context, IReadOnlyList<string> fileSpecs,
        CancellationToken token)
    {
        var result = await Run(context, ["resolve", "-n", .. fileSpecs], token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<string>>.Fail(P4Failure.Classify(result), FirstError(result));
        // With no conflicts p4 prints "<spec> - no file(s) to resolve." and exits 0. That line starts with "//",
        // so benign lines must be dropped before extracting paths, or a clean workspace reads as one conflict.
        return P4Query<IReadOnlyList<string>>.Ok(Lines(result)
            .Where(line => line.StartsWith("//", StringComparison.Ordinal) && !P4ProtocolTolerance.IsBenign(line))
            .Select(line => line.Split(" - ", 2)[0].Trim()).ToArray());
    }

    public async Task<P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>> Streams(P4CallContext context, string path,
        CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "streams", path], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>.Fail(P4Failure.Classify(result), FirstError(result));
        return P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>.Ok(
            P4CliRecords.Parse(result.StandardOutput).ToArray());
    }

    public async Task<P4Query<IReadOnlyDictionary<string, string>>> ReadStreamSpec(
        P4CallContext context, string stream, CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "stream", "-o", stream], token);
        if (result.ExitCode != 0)
            return P4Query<IReadOnlyDictionary<string, string>>.Fail(P4Failure.Classify(result), FirstError(result));
        return P4Query<IReadOnlyDictionary<string, string>>.Ok(P4CliRecords.Parse(result.StandardOutput).FirstOrDefault() ?? []);
    }

    // ---- changelist ----

    public async Task<P4Query<IReadOnlyList<P4ChangeSummary>>> Changes(P4CallContext context, string status,
        IReadOnlyList<string> fileSpecs, int? maxResults, CancellationToken token, string? clientFilter = null,
        bool longDescription = false)
    {
        var arguments = new List<string> { "-ztag", "changes", "-s", status };
        if (longDescription) arguments.Add("-l");
        if (clientFilter is not null) arguments.AddRange(["-c", clientFilter]);
        if (maxResults is { } limit) arguments.AddRange(["-m", limit.ToString()]);
        arguments.AddRange(fileSpecs);
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        if (result.ExitCode != 0 && !P4ProtocolTolerance.IsBenign(result))
            return P4Query<IReadOnlyList<P4ChangeSummary>>.Fail(P4Failure.Classify(result), FirstError(result));
        var changes = P4CliRecords.Parse(result.StandardOutput)
            .Where(record => record.ContainsKey("change"))
            .Select(record => new P4ChangeSummary(
                long.TryParse(P4CliRecords.Value(record, "change"), out var change) ? change : 0,
                long.TryParse(P4CliRecords.Value(record, "time"), out var seconds)
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                    : DateTimeOffset.MinValue,
                P4CliRecords.Value(record, "user"),
                P4CliRecords.Value(record, "desc").Trim()))
            .ToArray();
        return P4Query<IReadOnlyList<P4ChangeSummary>>.Ok(changes);
    }

    public async Task<P4Query<P4DescribeSummary>> Describe(P4CallContext context, long change, CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "describe", "-s", change.ToString()], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<P4DescribeSummary>.Fail(P4Failure.Classify(result), FirstError(result));
        var record = P4CliRecords.Parse(result.StandardOutput).FirstOrDefault() ?? [];
        var files = new List<P4DescribeFile>();
        for (var index = 0; record.TryGetValue($"depotFile{index}", out var depotFile); index++)
        {
            var action = record.TryGetValue($"action{index}", out var value) ? value : "";
            if (!int.TryParse(record.TryGetValue($"rev{index}", out var revisionText) ? revisionText : "", out var revision))
                return P4Query<P4DescribeSummary>.Fail(P4FailureKind.Unknown, $"无法读取 {depotFile} 在提交中的 revision");
            files.Add(new(depotFile, revision, action));
        }
        return P4Query<P4DescribeSummary>.Ok(new(change, files));
    }

    // ---- 变更操作 ----

    public async Task<P4Outcome> Sync(P4SyncRequest request, CancellationToken token)
    {
        if (request.RequireExistingFiles)
            return P4Outcome.Fail(P4FailureKind.Unknown, "精确文件清单需要 P4.NET 批量传输。");
        var arguments = new List<string> { "sync" };
        if (request.Mode == P4SyncMode.Safe) arguments.Add("-s");
        else if (request.Mode == P4SyncMode.Force) arguments.Add("-f");
        else if (request.Mode == P4SyncMode.Quiet) arguments.Add("-q");
        if (request.ParallelThreads is >= 0) arguments.Add($"--parallel=threads={ (request.ParallelThreads == 1 ? 0 : request.ParallelThreads) }");
        arguments.AddRange(request.FileSpecs);
        var sawSyncError = false;
        var onlyClobberErrors = true;
        var result = await Run(request.Context, arguments, token, line =>
        {
            request.OnInfoLine?.Invoke(line);
            if (P4SyncOutputParser.TryParseCompletedFile(line, out var path)) request.OnFileCompleted?.Invoke(path);
        }, Capture, onError: line =>
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            sawSyncError = true;
            onlyClobberErrors &= P4Failure.IsOnlyClobberProtected(line);
        }).ConfigureAwait(false);
        if (result.ExitCode == 0) return P4Outcome.Ok with { InfoLines = Lines(result) };
        var kind = P4Failure.Classify(result);
        // Inspect all streamed errors: the retained tail may have dropped an earlier, fatal error.
        if (kind == P4FailureKind.ClobberProtected && (!sawSyncError || !onlyClobberErrors))
            kind = P4FailureKind.Unknown;
        return P4Outcome.Fail(kind, FirstError(result), Lines(result));
    }

    public async Task<P4Outcome> RevertBuildCleanup(P4CallContext context, string fileSpec, CancellationToken token)
    {
        var result = await Run(context, ["revert", "-w", "-c", "default", fileSpec], token).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Outcome> RevertMetadataOnly(P4CallContext context, string? changeList, string fileSpec,
        CancellationToken token)
    {
        var arguments = new List<string> { "revert", "-k" };
        if (changeList is { } change) arguments.AddRange(["-c", change]);
        arguments.Add(fileSpec);
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Outcome> ResolveAuto(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token)
    {
        var result = await Run(context, ["resolve", "-am", .. fileSpecs], token).ConfigureAwait(false);
        return Outcome(result);
    }

    // ---- 工作区 ----

    public Task<P4Query<IReadOnlyList<P4ClientRecord>>> Clients(P4CallContext context, string? exactName,
        int? maxResults, CancellationToken token) => QueryClientsAsync(context, exactName, maxResults, null, token);

    public Task<P4Query<IReadOnlyList<P4ClientRecord>>> ClientsOwnedBy(P4CallContext context, string owner,
        string? nameFilter, CancellationToken token) => QueryClientsAsync(context, nameFilter, null, owner, token);

    private async Task<P4Query<IReadOnlyList<P4ClientRecord>>> QueryClientsAsync(P4CallContext context, string? exactName,
        int? maxResults, string? owner, CancellationToken token)
    {
        var arguments = new List<string> { "-ztag", "clients" };
        if (owner is not null) arguments.AddRange(["-u", owner]);
        if (exactName is { } name) arguments.AddRange(["-e", name]);
        if (maxResults is { } limit) arguments.AddRange(["-m", limit.ToString()]);
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<IReadOnlyList<P4ClientRecord>>.Fail(P4Failure.Classify(result), FirstError(result));
        var clients = P4CliRecords.Parse(result.StandardOutput)
            .Where(record => !string.IsNullOrWhiteSpace(P4CliRecords.Value(record, "client")))
            .Select(record => new P4ClientRecord(
                P4CliRecords.Value(record, "client"),
                P4CliRecords.Value(record, "Host"),
                P4CliRecords.Value(record, "Owner"),
                P4CliRecords.Value(record, "Root"),
                P4CliRecords.Value(record, "Stream")))
            .ToArray();
        return P4Query<IReadOnlyList<P4ClientRecord>>.Ok(clients);
    }

    public async Task<P4Query<P4ClientSpecRecord>> ReadClientSpec(P4CallContext context, string client, CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "-c", client, "client", "-o"], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<P4ClientSpecRecord>.Fail(P4Failure.Classify(result), FirstError(result));
        var spec = P4CliRecords.Parse(result.StandardOutput).FirstOrDefault() ?? [];
        return P4Query<P4ClientSpecRecord>.Ok(new P4ClientSpecRecord(client, spec));
    }

    public async Task<P4Outcome> CreateClient(P4CallContext context, string specForm, CancellationToken token)
    {
        var result = await Run(context, ["client", "-i"], token, standardInput: specForm).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Query<string>> ReadChangeSpec(P4CallContext context, long change, CancellationToken token)
    {
        var result = await Run(context, ["change", "-o", change.ToString()], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<string>.Fail(P4Failure.Classify(result), FirstError(result));
        return P4Query<string>.Ok(result.StandardOutput);
    }

    public async Task<P4Outcome> WriteChangeSpec(P4CallContext context, string specForm, CancellationToken token)
    {
        // 表单只走 stdin：描述里的引号、换行不能进命令行。
        var result = await Run(context, ["change", "-i"], token, standardInput: specForm).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Outcome> ReopenFiles(P4CallContext context, long change, IReadOnlyList<string> fileSpecs,
        CancellationToken token)
    {
        if (fileSpecs.Count == 0) return P4Outcome.Ok;
        var arguments = new List<string> { "reopen", "-c", change.ToString() };
        arguments.AddRange(fileSpecs);
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Outcome> SubmitChange(P4CallContext context, long change, CancellationToken token)
    {
        var result = await Run(context, ["submit", "-c", change.ToString()], token).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Query<string>> GetMaxProtection(P4CallContext context, CancellationToken token)
    {
        var result = await Run(context, ["-ztag", "protects", "-m"], token).ConfigureAwait(false);
        if (result.ExitCode != 0) return P4Query<string>.Fail(P4Failure.Classify(result), FirstError(result));
        var record = P4CliRecords.Parse(result.StandardOutput).FirstOrDefault() ?? [];
        return P4Query<string>.Ok(P4CliRecords.Value(record, "permMax"));
    }

    public async Task<P4Outcome> DeleteClient(P4CallContext context, string client, CancellationToken token, bool force = false,
        bool dropShelves = false)
    {
        var arguments = new List<string> { "client", "-d" };
        if (force) arguments.Add("-f");
        if (dropShelves && force) arguments.Add("-Fd");
        arguments.Add(client);
        var result = await Run(context, arguments, token).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Outcome> DeleteShelves(P4CallContext context, long change, CancellationToken token, bool force = false)
    {
        var id = change.ToString();
        var result = await Run(context, force ? ["shelve", "-d", "-f", "-c", id] : ["shelve", "-d", "-c", id], token).ConfigureAwait(false);
        return Outcome(result);
    }

    public async Task<P4Outcome> DeleteChange(P4CallContext context, long change, CancellationToken token, bool force = false)
    {
        var id = change.ToString();
        var result = await Run(context, force ? ["change", "-d", "-f", id] : ["change", "-d", id], token).ConfigureAwait(false);
        return Outcome(result);
    }

    // ---- 执行与解析 ----

    private Task<ProcessResult> Run(P4CallContext context, IReadOnlyList<string> arguments, CancellationToken token,
        Action<string>? accept = null, ProcessOutputCapture? capture = null, string? standardInput = null,
        Action<string>? onError = null)
    {
        // Explicit connection options precede the command; ordinary calls retain their existing shape.
        var globals = new List<string>();
        if (context.User is { } user) globals.AddRange(["-u", user]);
        if (context.Port is { } port) globals.AddRange(["-p", port]);
        if (context.Client is { } client) globals.AddRange(["-c", client]);
        var complete = globals.Concat(arguments).ToArray();
        return _runner.RunAsync("p4", complete, context.WorkingDirectory,
            standardInput: standardInput,
            output: (source, line) =>
            {
                accept?.Invoke(line);
                if (source == "stderr") onError?.Invoke(line);
            },
            cancellationToken: token, capture: capture);
    }

    private static P4Outcome Outcome(ProcessResult result)
    {
        if (result.ExitCode == 0 || P4ProtocolTolerance.IsBenign(result)) return P4Outcome.Ok with { InfoLines = Lines(result) };
        return P4Outcome.Fail(P4Failure.Classify(result), FirstError(result), Lines(result));
    }

    internal static IReadOnlyList<string> Lines(ProcessResult result, params string[] ignored) =>
        (result.StandardOutput + "\n" + result.StandardError)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !ignored.Any(message => line.Contains(message, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

    internal static string FirstError(ProcessResult result) =>
        result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
        ?? result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
        ?? $"p4 exit {result.ExitCode}";

    private static string Combine(ProcessResult result) => (result.StandardOutput + "\n" + result.StandardError).Trim();
}

/// <summary>tagged 记录解析（... key value 行，key 重复即新记录）。从原 P4WorkspaceService 收敛为 CLI 传输共用。</summary>
internal static class P4CliRecords
{
    public static IReadOnlyList<Dictionary<string, string>> Parse(string text)
    {
        var records = new List<Dictionary<string, string>>();
        Dictionary<string, string>? current = null;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (!raw.StartsWith("... ", StringComparison.Ordinal)) continue;
            var rest = raw[4..];
            var separator = rest.IndexOf(' ');
            var key = separator < 0 ? rest : rest[..separator];
            var value = separator < 0 ? "" : rest[(separator + 1)..];
            if (current == null || current.ContainsKey(key))
            {
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                records.Add(current);
            }
            current[key] = value.Trim();
        }
        return records;
    }

    public static string Value(IReadOnlyDictionary<string, string> record, string key) =>
        record.TryGetValue(key, out var value) ? value : "";
}

/// <summary>
///     p4 协议的良性空结果模式："file(s) not opened"、"no file(s) to resolve" 等。CLI 侧用于退出码豁免，
///     P4.NET 侧用于错误级豁免；模式来自 p4 官方命令输出，非猜测。
/// </summary>
internal static class P4ProtocolTolerance
{
    private static readonly string[] BenignPatterns =
    [
        "file(s) not opened",
        "no file(s) to resolve",
        "no file(s) to reconcile",
        "no such file(s)",
        "file(s) up-to-date",
        "no shelved files"
    ];

    public static bool IsBenign(ProcessResult result)
    {
        var text = result.StandardError + "\n" + result.StandardOutput;
        return IsBenign(text);
    }

    public static bool IsBenign(string text) =>
        !string.IsNullOrWhiteSpace(text) && text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(line => BenignPatterns.Any(pattern => line.Contains(pattern, StringComparison.OrdinalIgnoreCase)));
}
