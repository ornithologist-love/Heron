namespace Heron.Perforce;

public sealed record P4SyncEstimate(int Files, long Bytes, IReadOnlyDictionary<string, long> FileSizes);

/// <summary>
///     P4 调用上下文：目标 Workspace 与命令的工作目录。<see cref="Client"/> 为空表示使用机器默认环境
///     （由实现的 P4PORT/P4USER/P4CLIENT 解析决定）。同一显式身份可复用连接，工作目录仍随每条命令传递。
/// </summary>
public sealed record P4CallContext(string? Client, string WorkingDirectory)
{
    /// <summary>绑定工作区所属连接的登录身份；为空时继承机器环境。</summary>
    public string? User { get; init; }
    /// <summary>目标服务器地址，与 User 一同指定。</summary>
    public string? Port { get; init; }
    /// <summary>机器默认环境（无显式 client）。工作目录取当前目录。</summary>
    public static P4CallContext ForEnvironment() => new(null, Environment.CurrentDirectory);

    public static P4CallContext ForClient(string? client, string workingDirectory) => new(client, workingDirectory);

    public static P4CallContext ForConnection(string? client, string workingDirectory, string user, string port) =>
        string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(port)
            ? new(client, workingDirectory)
            : new(client, workingDirectory) { User = user, Port = port };
}

/// <summary>单条 P4 操作的结果：成功标志、失败分类、面向用户的细节与信息行。</summary>
public sealed record P4Outcome(bool Success, P4FailureKind Kind, string Detail, IReadOnlyList<string> InfoLines)
{
    public static P4Outcome Ok { get; } = new(true, P4FailureKind.None, "", []);

    public static P4Outcome Fail(P4FailureKind kind, string detail, IReadOnlyList<string>? infoLines = null) =>
        new(false, kind, detail, infoLines ?? []);
}

/// <summary>
///     查询结果：查询失败不抛异常，由调用方决定降级或报错（延续 ProcessResult.ExitCode 的检查风格，
///     但分类与细节由传输层结构化提供）。
/// </summary>
public sealed record P4Query<T>(bool Success, P4FailureKind Kind, string Detail, T Value)
{
    public static P4Query<T> Ok(T value) => new(true, P4FailureKind.None, "", value);
    public static P4Query<T> Fail(P4FailureKind kind, string detail) => new(false, kind, detail, default!);
}

/// <summary>where 的单条映射记录；<see cref="Unmapped"/> 为真表示该行是排除/未映射映射。</summary>
public sealed record P4Mapping(string DepotFile, string ClientFile, string LocalPath, bool Unmapped);

/// <summary>当前工作区已打开文件的完整条目（opened -ztag），用于 PendingList 展示。</summary>
public sealed record P4OpenedEntry(
    string DepotFile,
    string ClientFile,
    string Change,
    string Action,
    int HaveRevision,
    string FileType,
    string User);

/// <summary>当前工作区已打开文件的版本信息（fstat -Ro），用于拉新前的只读冲突判断。</summary>
public sealed record P4OpenedRevision(string DepotFile, int? HaveRevision, int? HeadRevision, string HeadType, string Action)
{
    public string HeadAction { get; init; } = "";
}

internal static class P4OpenedRevisionRecords
{
    public static P4Query<IReadOnlyList<P4OpenedRevision>> Parse(
        IEnumerable<IReadOnlyDictionary<string, string>> records)
    {
        var revisions = new List<P4OpenedRevision>();
        foreach (var record in records)
        {
            var parsed = ParseRecord(record);
            if (!parsed.Success) return P4Query<IReadOnlyList<P4OpenedRevision>>.Fail(parsed.Kind, parsed.Detail);
            revisions.Add(parsed.Value);
        }
        return P4Query<IReadOnlyList<P4OpenedRevision>>.Ok(revisions);
    }

    internal static P4Query<P4OpenedRevision> ParseRecord(IReadOnlyDictionary<string, string> record)
    {
        var depotFile = Value(record, "depotFile");
        if (!depotFile.StartsWith("//", StringComparison.Ordinal)
            || !TryRevision(Value(record, "haveRev"), out var haveRev)
            || !TryRevision(Value(record, "headRev"), out var headRev))
            return P4Query<P4OpenedRevision>.Fail(P4FailureKind.Unknown, $"fstat 返回无法识别的版本信息：{depotFile}");
        return P4Query<P4OpenedRevision>.Ok(new(depotFile, haveRev, headRev, Value(record, "headType"), Value(record, "action"))
        {
            HeadAction = Value(record, "headAction")
        });
    }

    private static string Value(IReadOnlyDictionary<string, string> record, string key) =>
        record.TryGetValue(key, out var value) ? value : "";

    private static bool TryRevision(string text, out int? revision)
    {
        revision = null;
        if (text.Length == 0) return true;
        if (!int.TryParse(text, out var number) || number < 0) return false;
        revision = number;
        return true;
    }
}

/// <summary>p4 info 的结构化结果（用户、默认 client、主机、服务端/代理地址）。</summary>
public sealed record P4ServerFacts(
    string UserName, string ClientName, string ClientHost, string ServerAddress, string ProxyAddress,
    string ClientRoot = "", string ClientStream = "");

/// <summary>changelist 摘要（changes 输出）。</summary>
public sealed record P4ChangeSummary(long Change, DateTimeOffset SubmittedAt, string User, string Description);

/// <summary>describe 的单文件条目。</summary>
public sealed record P4DescribeFile(string DepotFile, int Revision, string Action);

/// <summary>describe 的结构化结果。</summary>
public sealed record P4DescribeSummary(long Change, IReadOnlyList<P4DescribeFile> Files);

/// <summary>clients 输出的单条 client 摘要。</summary>
public sealed record P4ClientRecord(string Name, string Host, string Owner, string Root, string Stream);

/// <summary>client spec（client -o）的结构化结果；<see cref="Fields"/> 保留原始 tagged 字段（含 View0..N）。</summary>
public sealed record P4ClientSpecRecord(string Client, IReadOnlyDictionary<string, string> Fields)
{
    public string Root => Field("Root");
    public string Stream => Field("Stream");
    public string Owner => Field("Owner");
    public string Host => Field("Host");

    private string Field(string key) => Fields.TryGetValue(key, out var value) ? value : "";
}

/// <summary>sync 模式：对应 sync -s / -f / -q /（无标志）。</summary>
public enum P4SyncMode
{
    Normal,
    Safe,
    Force,
    Quiet
}

/// <summary>diff 模式：对应 diff -se（已修改）/ -sd（缺失）。</summary>
public enum P4DiffMode
{
    Edited,
    Missing
}

/// <summary>
///     sync 请求。模式与并发参数延续原有语义；<see cref="OnInfoLine"/> 流式回调把每条用户可见输出
///     （含完成文件行）实时交给调用方做进度与日志。
/// </summary>
public sealed record P4SyncRequest(P4CallContext Context, IReadOnlyList<string> FileSpecs, P4SyncMode Mode = P4SyncMode.Normal)
{
    /// <summary>精确文件清单中任一文件不存在时，不能把该批次视为已同步。</summary>
    public bool RequireExistingFiles { get; init; }
    /// <summary>Null inherits server defaults; 1 (or 0) disables parallel transfer; values above 1 select the thread count.</summary>
    public int? ParallelThreads { get; init; }
    public Action<string>? OnInfoLine { get; init; }
    public Action<string>? OnFileCompleted { get; init; }
}

/// <summary>
///     从节点需要的能力提取的 P4 调用接口：CLI 命令与文本解析的替代契约。实现拥有传输
///     （进程或原生连接），方法返回结构化结果；调用方不再拼接命令行、不再解析输出文本。
///     命令级失败一律以结果（<see cref="P4Outcome.Fail"/> / <see cref="P4Query{T}.Fail"/>）返回；
///     只有取消与实现级异常（无法建立传输）才抛出。非交互契约：任何实现都不得进入交互提示。
/// </summary>
public interface IP4Transport : IDisposable
{
    /// <summary>验证当前账号的已有票据后修正本地环境；拉新预检不改变默认工作区。</summary>
    Task<string> RepairEnvironment(string user, string port, string client, string root,
        IReadOnlyList<string> directories, CancellationToken token, bool setDefault = true) =>
        throw new NotSupportedException("当前 P4 传输不支持环境修正。");
    Task<P4Query<string>> ReadSetting(string name, CancellationToken token);
    Task<P4Outcome> SetDefaultClient(string client, CancellationToken token);
    // ---- 会话与身份 ----

    /// <summary>票据的非交互探测（等价 login -s），不修改票据文件。</summary>
    Task<P4TicketStatus> InspectTicket(P4CallContext context, CancellationToken token);

    /// <summary>信任的非交互探测（等价 trust -n，自动拒绝提示），不修改信任文件。</summary>
    Task<P4TrustStatus> InspectTrust(P4CallContext context, CancellationToken token);

    /// <summary>服务端信息（等价 p4 info 的 tagged 输出）。</summary>
    Task<P4Query<P4ServerFacts>> GetServerFacts(P4CallContext context, CancellationToken token);

    // ---- 查询 ----

    /// <summary>映射解析（等价 -ztag where）。未映射路径返回带 <see cref="P4Mapping.Unmapped"/> 的记录或失败。</summary>
    Task<P4Query<IReadOnlyList<P4Mapping>>> Where(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token);

    /// <summary>文件存在性查询（等价 -ztag files -e -m N）。</summary>
    Task<P4Query<IReadOnlyList<string>>> Files(P4CallContext context, string fileSpec, int maxResults, CancellationToken token);

    /// <summary>Return client paths for mapped files with a live head revision (fstat -Op).</summary>
    Task<P4Query<IReadOnlyList<string>>> LiveClientFiles(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        Task.FromResult(P4Query<IReadOnlyList<string>>.Fail(P4FailureKind.Unknown, "当前传输不支持批量查询已映射文件。"));

    /// <summary>目录浏览（等价 -ztag dirs [-C] dirSpec）；无子目录（"no such file(s)"）视为空结果而非失败。</summary>
    Task<P4Query<IReadOnlyList<string>>> Dirs(P4CallContext context, string dirSpec, CancellationToken token, bool clientMappedOnly = true) =>
        Task.FromResult(P4Query<IReadOnlyList<string>>.Fail(P4FailureKind.Unknown, "当前传输不支持目录浏览。"));

    /// <summary>同步预估（等价 -ztag sync -n），返回文件数、字节数与逐文件大小。</summary>
    Task<P4Query<P4SyncEstimate>> PreviewSync(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>同一条 sync -n 预估一批显式文件。缺失文件报错，空集合不得退化为整个工作区。</summary>
    Task<P4Query<P4SyncEstimate>> PreviewSyncBatch(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        Task.FromResult(P4Query<P4SyncEstimate>.Fail(P4FailureKind.Unknown, "当前传输不支持批量同步预估。"));

    /// <summary>sync -n 的预览行（待更新文件的用户可见行）；"file(s) up-to-date" 视为空结果而非失败。</summary>
    Task<P4Query<IReadOnlyList<string>>> SyncPreview(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>opened 文件（等价 -ztag opened）；返回 opened 文件的 depot 路径。空结果不是失败。</summary>
    Task<P4Query<IReadOnlyList<string>>> OpenedFiles(P4CallContext context, string? fileSpec, CancellationToken token);

    /// <summary>opened 完整条目（等价 -ztag opened）；返回每个已打开文件的 depot 路径、所属 CL、动作、版本与类型。</summary>
    Task<P4Query<IReadOnlyList<P4OpenedEntry>>> OpenedEntries(P4CallContext context, string? fileSpec, CancellationToken token) =>
        Task.FromResult(P4Query<IReadOnlyList<P4OpenedEntry>>.Fail(P4FailureKind.Unknown, "当前传输不支持查询 opened 详情。"));

    /// <summary>只查询当前工作区已打开文件的 have/head 版本及文件类型（fstat -Ro）。</summary>
    Task<P4Query<IReadOnlyList<P4OpenedRevision>>> OpenedRevisions(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>diff -se / -sd 的影响文件行（用户可见的展示行）。</summary>
    Task<P4Query<IReadOnlyList<string>>> Diff(P4CallContext context, string fileSpec, P4DiffMode mode, CancellationToken token);

    /// <summary>reconcile -n -a 的预览行；"no file(s) to reconcile" 视为空结果而非失败。</summary>
    Task<P4Query<IReadOnlyList<string>>> ReconcilePreview(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>resolve -n 的未解决文件标识；CLI 解析与 SDK tagged 字段提取均由传输负责。</summary>
    Task<P4Query<IReadOnlyList<string>>> ResolvePreview(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token);

    /// <summary>streams 查询，返回原始 tagged 字段记录（Stream/Name/Parent 等）。</summary>
    Task<P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>> Streams(P4CallContext context, string path, CancellationToken token);

    /// <summary>读取现有流的定义（stream -o），包含 Paths、Remapped、Ignored 等映射字段。</summary>
    Task<P4Query<IReadOnlyDictionary<string, string>>> ReadStreamSpec(P4CallContext context, string stream, CancellationToken token) =>
        Task.FromResult(P4Query<IReadOnlyDictionary<string, string>>.Fail(P4FailureKind.Unknown, "当前传输不支持读取 Stream 定义。"));

    // ---- changelist ----

    /// <summary>changes 查询（等价 -ztag changes [-l] -s status -m N specs）。</summary>
    Task<P4Query<IReadOnlyList<P4ChangeSummary>>> Changes(P4CallContext context, string status,
        IReadOnlyList<string> fileSpecs, int? maxResults, CancellationToken token, string? clientFilter = null,
        bool longDescription = false);

    /// <summary>describe 查询（等价 -ztag describe -s N）。</summary>
    Task<P4Query<P4DescribeSummary>> Describe(P4CallContext context, long change, CancellationToken token);

    /// <summary>读取 CL 表单（等价 change -o N），返回原始 spec 文本，供调用方只改需要改的字段。</summary>
    Task<P4Query<string>> ReadChangeSpec(P4CallContext context, long change, CancellationToken token) =>
        Task.FromResult(P4Query<string>.Fail(P4FailureKind.Unknown, "当前 P4 传输不支持读取 CL 表单。"));

    /// <summary>
    /// 提交 CL 表单（等价 change -i，spec 经输入通道传入，绝不进命令行）。
    /// 用于新建 CL 与修改已有 CL 的描述；成功时返回 p4 的输出行（新建时含 "Change N created."）。
    /// </summary>
    Task<P4Outcome> WriteChangeSpec(P4CallContext context, string specForm, CancellationToken token) =>
        Task.FromResult(P4Outcome.Fail(P4FailureKind.Unknown, "当前 P4 传输不支持写入 CL 表单。"));

    /// <summary>
    /// 把已打开文件挪到另一个 CL（等价 reopen -c N specs）。<paramref name="change"/> 为 0 表示移回 default。
    /// 这是“移动”而非“复制”：文件会从原 CL 迁走。
    /// </summary>
    Task<P4Outcome> ReopenFiles(P4CallContext context, long change, IReadOnlyList<string> fileSpecs, CancellationToken token) =>
        Task.FromResult(P4Outcome.Fail(P4FailureKind.Unknown, "当前 P4 传输不支持挪动 CL 文件。"));

    /// <summary>
    /// 提交 CL（等价 submit -c N）。服务端 trigger（提交检测、白名单）在此照常生效，
    /// 因为这就是一次普通的 p4 submit。
    /// </summary>
    Task<P4Outcome> SubmitChange(P4CallContext context, long change, CancellationToken token) =>
        Task.FromResult(P4Outcome.Fail(P4FailureKind.Unknown, "当前 P4 传输不支持提交 CL。"));

    // ---- 变更操作 ----

    /// <summary>同步（等价 sync [-s|-f|-q] [--parallel=threads=N] specs），进度经 <see cref="P4SyncRequest.OnInfoLine"/> 流式回调。</summary>
    Task<P4Outcome> Sync(P4SyncRequest request, CancellationToken token);

    /// <summary>构建清理：revert -w -c default（丢弃 default 改动并删除待添加文件）；"file(s) not opened" 视为成功。</summary>
    Task<P4Outcome> RevertBuildCleanup(P4CallContext context, string fileSpec, CancellationToken token);

    /// <summary>仅清元数据的 revert -k（可选指定 CL，保留本地文件）；"file(s) not opened" 视为成功。</summary>
    Task<P4Outcome> RevertMetadataOnly(P4CallContext context, string? changeList, string fileSpec, CancellationToken token);

    /// <summary>自动合并（resolve -am）；"no file(s) to resolve" 视为成功。</summary>
    Task<P4Outcome> ResolveAuto(P4CallContext context, IReadOnlyList<string> fileSpecs, CancellationToken token);

    // ---- 工作区 ----

    /// <summary>clients 查询（等价 -ztag clients [-e name] [-m N]）。</summary>
    Task<P4Query<IReadOnlyList<P4ClientRecord>>> Clients(P4CallContext context, string? exactName, int? maxResults, CancellationToken token);

    /// <summary>查询指定 Owner 的工作区（等价 clients -u）；Owner 不改变连接身份。</summary>
    async Task<P4Query<IReadOnlyList<P4ClientRecord>>> ClientsOwnedBy(P4CallContext context, string owner, string? nameFilter, CancellationToken token)
    {
        var result = await Clients(context, nameFilter, null, token).ConfigureAwait(false);
        return result.Success
            ? P4Query<IReadOnlyList<P4ClientRecord>>.Ok(result.Value.Where(client => client.Owner == owner).ToArray())
            : result;
    }

    /// <summary>读取 client spec（等价 -ztag client -o）。</summary>
    Task<P4Query<P4ClientSpecRecord>> ReadClientSpec(P4CallContext context, string client, CancellationToken token);

    /// <summary>创建 client（等价 client -i，spec 表单经输入通道传入，绝不进命令行）。</summary>
    Task<P4Outcome> CreateClient(P4CallContext context, string specForm, CancellationToken token);

    /// <summary>只读查询当前 P4 用户的最高权限（protects -m）；无法确认时不能执行管理员删除命令。</summary>
    Task<P4Query<string>> GetMaxProtection(P4CallContext context, CancellationToken token) =>
        Task.FromResult(P4Query<string>.Fail(P4FailureKind.PermissionDenied, "当前 P4 传输无法确认管理员权限。"));

    /// <summary>删除 client（等价 client -d [-f [-Fs|-Fd]]）；<paramref name="force"/> 用于删除他人 Workspace，
    ///     <paramref name="dropShelves"/>（需 force）以 -Fd 连同 shelved 内容一起删除。</summary>
    Task<P4Outcome> DeleteClient(P4CallContext context, string client, CancellationToken token, bool force = false,
        bool dropShelves = false);

    /// <summary>删除 shelved CL（等价 shelve -d [-f] -c N）；<paramref name="force"/> 用于删除他人 shelved 内容，需要 admin 权限。</summary>
    Task<P4Outcome> DeleteShelves(P4CallContext context, long change, CancellationToken token, bool force = false);

    /// <summary>删除 pending CL（等价 change -d [-f] N）；<paramref name="force"/> 用于删除他人 CL，需要 admin 权限。</summary>
    Task<P4Outcome> DeleteChange(P4CallContext context, long change, CancellationToken token, bool force = false);
}

/// <summary>
///     进程级默认传输使用 P4.NET，连接延迟到第一条命令。宿主可在启动早期调用
///     <see cref="Use"/> 注入自定义传输；CLI 兼容传输需要显式选择。
/// </summary>
public static class P4TransportEnvironment
{
    private static IP4Transport? _current;
    private static readonly object Gate = new();

    public static IP4Transport Default { get { lock (Gate) return _current ??= new Net.P4NetTransport(); } }

    public static void Use(IP4Transport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        lock (Gate) _current = transport;
    }

    /// <summary>释放当前默认传输；使用进程默认传输的宿主应在退出时调用。</summary>
    public static void DisposeDefault()
    {
        IP4Transport? current;
        lock (Gate) { current = _current; _current = null; }
        try { current?.Dispose(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }
}
