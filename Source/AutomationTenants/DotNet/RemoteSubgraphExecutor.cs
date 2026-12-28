using Heron.Pregel.Automation;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Heron.Pregel;

namespace Heron.AutomationTenants;

/// <summary>Dispatches complete installed subgraphs; the parent engine still owns dependencies and typed results.</summary>
public sealed class RemoteSubgraphExecutor(AutomationHost host, AutomationRunContext context, string? serverUrl)
    : IPregelMutationRunner
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20) };
    private readonly Lazy<string> _server = new(() => ResolveServer(serverUrl));

    public static void Configure(AutomationHost host, string? serverUrl = null, string? tenantId = null)
    {
        host.MutationRunnerFactory = context => new RemoteSubgraphExecutor(host, context, serverUrl);
        host.ResourceCoordinatorFactory = context => RemotePregelResourceCoordinator.ForInstance(
            serverUrl, tenantId, context.RemoteRequestId, context.RunId, taskId: context.Task.Id);
    }

    public static string ResolveServer(string? explicitUrl = null)
    {
        var configured = !string.IsNullOrWhiteSpace(explicitUrl) ? explicitUrl
            : RemoteAutomationEnvironment.Current.DefaultServerUrl();
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("远程图调度地址必须是 HTTP(S) 服务地址。");
        return uri.AbsoluteUri.TrimEnd('/');
    }

    public async ValueTask<PregelMutationExecutionResult> ExecuteAsync(PregelMutationExecutionRequest request,
        IPregelRunObserver observer, CancellationToken cancellationToken, CancellationToken finalizationCancellationToken)
    {
        var binding = context.ResolveRemoteTask?.Invoke(request);
        var taskId = binding == null ? DispatchTaskId() : RemoteAutomationOfficialScripts.TaskId(binding.SourceId);
        var parameters = binding?.Parameters ?? context.Task.Parameters;
        if (binding != null) request = BindTask(request, binding);
        var server = _server.Value;
        var resources = context.ResourceCoordinator as RemotePregelResourceCoordinator
            ?? throw new PregelException("subgraph_resources_missing", "跨机器子图需要先接入统一 Pregel 资源协调。");
        // Reconnecting the parent queries the original child; it never grants a new inherited scope.
        var definition = request with
        {
            ResumeValue = null, ResumeInterruptId = null, ParentResourceContext = null,
            ResourceAdmission = null, ResourceQueueTimeout = null
        };
        var directory = Path.Combine(context.StateRoot, "remote-subgraphs", context.RunId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Hash(request.ChildRunId) + ".json");
        var fingerprint = binding == null ? Hash(JsonSerializer.Serialize(definition, Json))
            : Hash(JsonSerializer.Serialize(new { taskId, parameters, definition }, Json));
        var journal = File.Exists(path)
            ? JsonSerializer.Deserialize<Journal>(await File.ReadAllTextAsync(path, CancellationToken.None), Json)
                ?? throw new InvalidDataException("远程子图调用记录损坏。")
            : new Journal { Server = server, RequestHash = fingerprint };
        if (journal.Server != server || journal.RequestHash != fingerprint)
            throw new PregelException("subgraph_invocation_changed", "远程子图的服务地址、机器或输入已变化，保留原调用，未重新派发。");
        if (journal.Invocation == null)
        {
            if (request.ParentResourceContext == null)
                throw new PregelException("subgraph_resources_missing", "跨机器子图缺少父图的资源作用域。");
            var timeout = request.ResourceQueueTimeout ?? context.ResourceQueueTimeout;
            journal.Invocation = request with
            {
                ResumeValue = null, ResumeInterruptId = null,
                ResourceAdmission = request.ResourceAdmission ?? new PregelResourceAdmission(
                    "remote-resource-" + Hash(request.ChildRunId)[..32],
                    timeout is { } duration ? DateTimeOffset.UtcNow + duration : null)
            };
            Save(path, journal);
        }
        // Resource ownership is an execution-segment fact. A resumed parent may have a new
        // lease; an already dispatched child keeps its original request and is never rebound.
        var invocation = journal.Invocation;

        using var stopLifetime = new CancellationTokenSource();
        DateTimeOffset? stoppingAt = null;
        var connected = true;
        string? lastState = null;
        string? targetMachine = request.Target.StartsWith("pool:", StringComparison.Ordinal) ? null : request.Target;
        while (true)
        {
            var stopping = cancellationToken.IsCancellationRequested || finalizationCancellationToken.IsCancellationRequested;
            if (stopping && stoppingAt is null)
            {
                if (!journal.Submitted && journal.RemoteId.Length == 0)
                    return new(request.ChildRunId, PregelRunStatus.Cancelled);
                stoppingAt = DateTimeOffset.UtcNow;
                // The request body token is already cancelled. A separate bounded lifetime sends one durable stop.
                stopLifetime.CancelAfter(TimeSpan.FromSeconds(15));
            }
            if (stoppingAt is { } since && DateTimeOffset.UtcNow - since > TimeSpan.FromSeconds(15))
                return PendingStop(request, journal.RemoteId);

            try
            {
                ChildRun? run = journal.RemoteId.Length == 0 ? null
                    : await PostAsync<ChildRun>("children/" + journal.RemoteId, Owner(), stopLifetime.Token);
                if (!string.IsNullOrEmpty(run?.MachineName)) targetMachine = run.MachineName;
                // Never abandon an uncertain POST. Repeating this immutable invocation resolves to its original child id.
                if (run is null)
                {
                    var snapshot = context.ReadSnapshot?.Invoke()
                        ?? throw new InvalidOperationException("父图尚无持久执行记录，不能派发子图。");
                    journal.Submitted = true;
                    Save(path, journal);
                    run = await PostAsync<ChildRun>("children", new
                    {
                        machine_name = Environment.MachineName,
                        tenant_id = resources.TenantId,
                        parent_local_run_id = context.RunId,
                        parent_snapshot = RunProgress.View(snapshot),
                        target_machine_name = request.Target,
                        cancel_requested = stopping,
                        task_id = taskId,
                        child_source_id = binding?.SourceId,
                        parameters,
                        subgraph = invocation
                    }, stopLifetime.Token);
                    journal.RemoteId = run.Id;
                    Save(path, journal);
                    Notify(observer, request, "subgraph.dispatched", $"子图目标：{request.Target}", run.Id);
                    if (!string.IsNullOrEmpty(run.MachineName)) targetMachine = run.MachineName;
                }

                if (stopping && !journal.StopSent)
                {
                    run = await PostAsync<ChildRun>("children/" + journal.RemoteId + "/stop", Owner(), stopLifetime.Token);
                    journal.StopSent = true;
                    Save(path, journal);
                }
                if (!connected)
                {
                    Notify(observer, request, "subgraph.reconnected", "已重新连接原子图，未创建新执行。", journal.RemoteId);
                    connected = true;
                }
                if (lastState != run.State)
                {
                    lastState = run.State;
                    Notify(observer, request, "subgraph.state", run.Detail.Length > 0 ? run.Detail : run.State, journal.RemoteId);
                }

                var moreLogs = await ForwardLogsAsync(request, journal, path, observer, stopLifetime.Token);
                var childResult = ReadResult(run);
                if (moreLogs) continue;
                if (run.State == "succeeded")
                {
                    if (run.Output is null) throw new InvalidDataException("远端子图已结束但缺少编码输出，未返回默认结果。");
                    if (run.LogsComplete) return new(request.ChildRunId, PregelRunStatus.Completed, run.Output);
                }
                if (run.State == "cancelled" && run.LogsComplete)
                    return childResult is { Status: PregelRunStatus.Cancelled } ? childResult
                        : new(request.ChildRunId, PregelRunStatus.Cancelled);
                if (run.State is "failed" or "skipped" && run.LogsComplete)
                    return childResult is { Status: PregelRunStatus.Failed } ? childResult
                        : new(request.ChildRunId, PregelRunStatus.Failed,
                            Error: run.CancellationFailure ?? new("remote_subgraph_failed", run.Detail.Length > 0 ? run.Detail : "远端子图执行失败。"));
                if (run.State == "unknown")
                    return new(request.ChildRunId, PregelRunStatus.Failed,
                        Error: new("remote_subgraph_unknown", "远端已无法确认子图结果；可从失败处重试。"));
                if (run.State == "awaiting_review" && !stopping)
                {
                    var reason = $"子图在 {targetMachine ?? request.Target} 等待人工确认。请在目标机器完成审核，再继续父图。";
                    return new(request.ChildRunId, PregelRunStatus.Interrupted,
                        Interrupt: new(childResult?.Interrupt?.InterruptId ?? journal.RemoteId, reason, null));
                }
                if (moreLogs) continue;
            }
            catch (Exception error) when (IsTransient(error))
            {
                if (stoppingAt != null && stopLifetime.IsCancellationRequested) return PendingStop(request, journal.RemoteId);
                if (connected)
                {
                    Notify(observer, request, "subgraph.disconnected", "调度连接中断；等待恢复并查询原调用，不换机器重跑。", journal.RemoteId);
                    connected = false;
                }
            }
            catch (RemoteCallException error) when (journal.RemoteId.Length > 0)
            {
                return new(request.ChildRunId, PregelRunStatus.Failed,
                    Error: new("remote_subgraph_unavailable", error.Message));
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stopLifetime.Token); }
            catch (OperationCanceledException) { return PendingStop(request, journal.RemoteId); }
        }
    }

    private string TenantId => (context.ResourceCoordinator as RemotePregelResourceCoordinator)?.TenantId ?? "";

    private object Owner() => new
        { machine_name = Environment.MachineName, tenant_id = TenantId, parent_local_run_id = context.RunId };

    internal static PregelMutationExecutionRequest BindTask(PregelMutationExecutionRequest request, AutomationSubgraphTask task)
    {
        if (!AutomationScriptRevision.IsValidId(task.SourceId) || task.SourceId == "Shared")
            throw new PregelException("subgraph_task_invalid", "子图需要独立的已发布脚本源。");
        var invocation = request with
        {
            RootGraphFingerprint = task.Root.Definition.Fingerprint,
            MutationPath = task.Path.ToArray()
        };
        // Only the enclosing root and path change. The original leaf, input codec and call identity must still match.
        PregelMutations.Resolve(task.Root, invocation);
        return invocation;
    }

    private string DispatchTaskId()
    {
        if (host.CloudTask(context.Task) is { } registered) return registered.Id;
        var path = host.Scripts.SavedScriptPath(context.Task.TemplateId);
        if (path is null) return context.Task.Id;
        var relative = Path.GetRelativePath(RemoteAutomationEnvironment.Current.ScriptsRoot(), path);
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !Path.IsPathRooted(relative) && parts.Length > 1 && parts[0] is not ("." or "..")
            ? RemoteAutomationOfficialScripts.TaskId(parts[0]) : context.Task.Id;
    }

    private async Task<bool> ForwardLogsAsync(PregelMutationExecutionRequest request, Journal journal, string journalPath,
        IPregelRunObserver observer, CancellationToken token)
    {
        var page = await PostAsync<LogPage>("children/" + journal.RemoteId + "/logs", new
        {
            machine_name = Environment.MachineName, tenant_id = TenantId, parent_local_run_id = context.RunId,
            after = journal.Cursor, limit = 500
        }, token);
        foreach (var line in page.Lines)
        {
            if (line.Sequence <= journal.Cursor) continue;
            try
            {
                // A record may include separately stored nested evidence; the root stream already embeds those events.
                var value = JsonSerializer.Deserialize<PregelRunEvent>(line.Raw);
                if (value?.RunId.Value == request.ChildRunId) observer.OnEvent(value);
            }
            catch (JsonException)
            {
                Notify(observer, request, "subgraph.log", line.Text, journal.RemoteId);
            }
        }
        if (page.NextCursor < journal.Cursor) throw new InvalidDataException("子图日志游标倒退，保留原读取位置。");
        journal.Cursor = page.NextCursor;
        Save(journalPath, journal);
        return page.HasMore;
    }

    private static PregelMutationExecutionResult? ReadResult(ChildRun run)
    {
        if (run.Snapshot is not { ValueKind: JsonValueKind.Object } snapshot
            || !snapshot.TryGetProperty("subgraph_result", out var result) || result.ValueKind == JsonValueKind.Null) return null;
        return result.Deserialize<PregelMutationExecutionResult>(Json);
    }

    private async Task<T> PostAsync<T>(string path, object payload, CancellationToken token)
    {
        using var response = await Http.PostAsJsonAsync(_server.Value + "/api/agent/automation/" + path, payload, Json, token);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("远程图调度服务暂不可用。", null, response.StatusCode);
            var message = "远程图调度拒绝调用（" + (int)response.StatusCode + "）。";
            try
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, token);
                if (body.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.String)
                    message = value.GetString() ?? message;
            }
            catch (JsonException) { }
            throw new RemoteCallException(message);
        }
        return await response.Content.ReadFromJsonAsync<T>(Json, token)
            ?? throw new InvalidDataException("远程图调度响应为空。");
    }

    private static bool IsTransient(Exception error) => error is HttpRequestException or TaskCanceledException
        || error is OperationCanceledException;
    private static PregelMutationExecutionResult PendingStop(PregelMutationExecutionRequest request, string remoteId) =>
        new(request.ChildRunId, PregelRunStatus.Failed,
            Error: new("remote_subgraph_stop_pending", "已请求停止远端子图，尚未确认其收尾结束；远端调用 " + remoteId));
    private static void Notify(IPregelRunObserver observer, PregelMutationExecutionRequest request, string kind, string text, string remoteId) =>
        observer.OnEvent(new(new(request.ChildRunId), kind, text, Source: "remote",
            Data: JsonSerializer.SerializeToElement(new { machine_name = request.Target, remote_run_id = remoteId })));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static void Save(string path, Journal journal)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(journal, Json)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private sealed class RemoteCallException(string message) : Exception(message);
    private sealed class Journal
    {
        public string Server { get; init; } = "";
        public string RequestHash { get; init; } = "";
        public bool Submitted { get; set; }
        public string RemoteId { get; set; } = "";
        public long Cursor { get; set; }
        public bool StopSent { get; set; }
        public PregelMutationExecutionRequest? Invocation { get; set; }
    }
    private sealed record ChildRun(string Id, string State, string Detail, bool LogsComplete,
        PregelEncodedValue? Output, JsonElement? Snapshot, string? MachineName, PregelError? CancellationFailure);
    private sealed record LogLine(long Sequence, string Raw, string Text);
    private sealed record LogPage(LogLine[] Lines, long NextCursor, bool HasMore);
}
