using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heron.Pregel;

namespace Heron.Pregel.Automation;

/// <summary>Runs one installed mutation template with encoded input, independently of the root task's business form.</summary>
internal sealed class AutomationSubgraphScript : IAutomationReviewTemplate, IAutomationSubgraphResultReader
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly string _path;
    private readonly string _root;
    private readonly CompiledPregelGraph _graph;
    private readonly PregelMutationExecutionRequest _request;
    private readonly PregelMutationTarget _definition;
    private readonly PregelEngine _engine;

    internal AutomationSubgraphScript(string id, string path, string root, CompiledPregelGraph graph,
        PregelMutationExecutionRequest request)
    {
        Id = id; _path = path; _root = root; _graph = graph; _request = request;
        _definition = PregelMutations.Resolve(graph, request);
        _engine = new PregelEngine(new FilePregelCheckpointStore(Path.Combine(root, "checkpoints")));
    }

    public string Id { get; }
    public string Title => _definition.Definition.GraphId;
    public IReadOnlyList<AutomationField> Fields => [];
    public string? Validate(AutomationTask task) => TargetProblem(_request.Target);
    internal static bool IsCurrentMachine(string target) =>
        string.Equals(target, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    private static string? TargetProblem(string target) => !string.IsNullOrWhiteSpace(target) && !IsCurrentMachine(target)
        ? $"子图目标“{target}”与当前执行机器不一致" : null;
    public IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task) => AutomationStepTopology.FromGraph(_definition.Definition);

    public Task<AutomationRunResult> RunAsync(AutomationRunContext context, CancellationToken token) =>
        ExecuteAsync(context, new RunState(_request, 1), _request, token);

    public async Task<AutomationRunResult> ReviewAsync(AutomationRunContext context, AutomationReview review,
        AutomationReviewDecision decision, CancellationToken token)
    {
        if (decision.Action is not (AutomationReviewAction.Approve or AutomationReviewAction.Abandon))
            throw new InvalidOperationException("子图只支持确认继续或终止");
        var state = await ReadStateAsync(context.RunId, token).ConfigureAwait(false);
        EnsureSameRequest(state.Request);
        var checkpoint = await _engine.GetStateAsync(new(_request.ChildRunId), token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("子图检查点不存在，未重新执行流程");
        var request = _request with { ResumeInterruptId = null, ResumeValue = null };
        var executeToken = token;
        var abandoning = state.AbandonRequested || decision.Action == AutomationReviewAction.Abandon;
        // Cancelling an interrupted child enters its Finally without executing ordinary nodes.
        if (abandoning) executeToken = new CancellationToken(true);
        else if (checkpoint.Interrupt is { } interrupt)
        {
            if (review.Id != interrupt.InterruptId || decision.ContentHash != Hash(InterruptContent(interrupt.Reason, interrupt.Payload)))
                throw new InvalidOperationException("子图中断已变化，请重新载入后再确认");
            request = request with { ResumeInterruptId = interrupt.InterruptId, ResumeValue = interrupt.Payload?.Copy() };
        }
        else throw new InvalidOperationException("子图不在人工确认节点，未重新执行流程");
        state = state with { Revision = state.Revision + 1, AbandonRequested = abandoning };
        return await ExecuteAsync(context, state, request, executeToken).ConfigureAwait(false);
    }

    public async Task<AutomationRunResult?> ReadCompletedResultAsync(AutomationRunRecord record, CancellationToken token)
    {
        if (TargetProblem(_request.Target) is { } problem)
            throw new PregelException("subgraph_target_mismatch", problem);
        var checkpoint = await _engine.GetStateAsync(new(_request.ChildRunId), token).ConfigureAwait(false);
        if (checkpoint?.Status != PregelRunStatus.Completed) return null;
        // Core only reads the committed output for a terminal child. It never executes its body again.
        var result = await _engine.RunMutationAsync(_graph, _request with { ResumeInterruptId = null, ResumeValue = null },
            cancellationToken: token).ConfigureAwait(false);
        var state = await ReadStateAsync(record.RunId, token).ConfigureAwait(false);
        EnsureSameRequest(state.Request);
        return await PersistResultAsync(record.RunId, state, result).ConfigureAwait(false);
    }

    private async Task<AutomationRunResult> ExecuteAsync(AutomationRunContext context, RunState state,
        PregelMutationExecutionRequest request, CancellationToken token)
    {
        if (TargetProblem(request.Target) is { } problem)
            throw new PregelException("subgraph_target_mismatch", problem);
        await WriteStateAsync(context.RunId, state).ConfigureAwait(false);
        // Remote invocations keep their original parent lease across this execution segment.
        var rejectNodeInterruptsWith = new PregelError("subgraph_remote_review_unsupported",
            "跨机器子图暂不支持人工审核恢复，请将审核放在服务器父图或本地执行。");
        var options = new PregelRunOptions(Observer: context.Observer,
            FinalizationCancellationToken: context.FinalizationCancellationToken)
        {
            MutationRunner = new HostMutationRunner(_engine, _graph, context.MutationRunner, rejectNodeInterruptsWith),
            RejectNodeInterruptsWith = rejectNodeInterruptsWith
        };
        var directory = Path.IsPathFullyQualified(_path) ? Path.GetDirectoryName(_path)! : RunDirectory(_root, context.RunId);
        using var aiScope = AutomationRuntime.EnterScriptScope(context.Task.Id, directory);
        PregelMutationExecutionResult result;
        try
        {
            result = await _engine.RunMutationAsync(_graph, request, options, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Node failures already went through the child's Finally inside the engine. An exception here is an
            // infrastructure error: publish the child as failed; the parent can continue from the failure.
            var reason = new PregelError(error is PregelException pregel ? pregel.Code : "subgraph_execution_failed", error.Message);
            PregelRunResult? closed = null;
            try { closed = await _engine.CloseStoppedRunAsync(new(request.ChildRunId), reason, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception closeError) { Serilog.Log.Warning(closeError, "[Automation] could not close child run {RunId}", request.ChildRunId); }
            if (closed is { Status: PregelRunStatus.Completed })
            {
                // The child committed its result before the error; read it without executing the body again.
                result = await _engine.RunMutationAsync(_graph, request with { ResumeInterruptId = null, ResumeValue = null },
                    options, CancellationToken.None).ConfigureAwait(false);
                return await PersistResultAsync(context.RunId, state, result).ConfigureAwait(false);
            }
            var failed = new PregelMutationExecutionResult(request.ChildRunId, closed?.Status ?? PregelRunStatus.Failed,
                Error: closed?.Error ?? reason,
                Interrupt: closed?.Interrupt is { } interrupt ? new(interrupt.InterruptId, interrupt.Reason, interrupt.Payload?.Copy()) : null);
            return await PersistResultAsync(context.RunId, state, failed).ConfigureAwait(false);
        }
        return await PersistResultAsync(context.RunId, state, result).ConfigureAwait(false);
    }

    private async Task<AutomationRunResult> PersistResultAsync(string runId, RunState state, PregelMutationExecutionResult result)
    {
        if (result.Status == PregelRunStatus.Completed)
        {
            if (result.Output == null || result.Output.CodecId != _definition.OutputCodecId)
                throw new InvalidDataException("子图成功检查点缺少匹配的编码结果，未发布成功状态");
            var output = Path.Combine(RunDirectory(_root, runId), "result.json");
            await WriteAtomicAsync(output, JsonSerializer.Serialize(result.Output, Json)).ConfigureAwait(false);
        }
        await WriteStateAsync(runId, state with { Result = result }).ConfigureAwait(false);
        var finished = Describe(result, state.Revision);
        return result.Status == PregelRunStatus.Completed
            ? finished with { ArtifactPath = Path.Combine(RunDirectory(_root, runId), "result.json") } : finished;
    }

    private static AutomationRunResult Describe(PregelMutationExecutionResult result, int revision, string? detail = null)
    {
        AutomationRunResult value;
        if (result.Status == PregelRunStatus.Completed)
            // A completed child whose encoded output was not published yet is read back by RecoverSubgraphOutputAsync.
            value = result.Output == null
                ? AutomationRunResult.Failed("子图已完成，结果尚未读取")
                : AutomationRunResult.Succeeded("子图执行完成") with { EncodedOutput = result.Output.Copy() };
        else if (result.Status == PregelRunStatus.Cancelled) value = AutomationRunResult.Cancelled(result.Error?.Message ?? "子图已取消");
        else if (result.Status == PregelRunStatus.Interrupted && result.Interrupt is { } interrupt)
        {
            var content = InterruptContent(interrupt.Reason, interrupt.Payload);
            value = AutomationRunResult.AwaitingReview(new(interrupt.InterruptId, revision, interrupt.Reason,
                content, Hash(content), DateTimeOffset.UtcNow, detail ?? "")
                { CanRevise = false, ApproveLabel = "确认并继续" }, "子图等待人工确认");
        }
        else value = AutomationRunResult.Failed(result.Error?.Message ?? detail ?? "子图执行失败");
        return value with { SubgraphResult = result };
    }

    private static PregelMutationExecutionResult FromCheckpoint(string id, PregelCheckpoint checkpoint) => new(id,
        checkpoint.Status, null, checkpoint.Error,
        checkpoint.Interrupt is { } interrupt ? new(interrupt.InterruptId, interrupt.Reason, interrupt.Payload?.Copy()) : null);

    internal static AutomationRunResult? RecoverInterrupted(string stateRoot, string templateId, AutomationRunRecord record)
    {
        if (record.Subgraph is not { } request) return null;
        var root = Path.Combine(stateRoot, "script-runs", SafeSegment(templateId));
        try
        {
            var file = StateFile(root, record.RunId);
            if (!File.Exists(file)) return AutomationRunResult.Failed("子图进程在创建持久运行前退出");
            var state = JsonSerializer.Deserialize<RunState>(File.ReadAllText(file), Json)
                ?? throw new InvalidDataException("子图运行记录损坏");
            if (state.Request.ChildRunId != request.ChildRunId || state.Request.GraphFingerprint != request.GraphFingerprint)
                throw new InvalidDataException("子图记录身份与请求不一致");
            if (state.Result is { Status: PregelRunStatus.Completed, Output: not null } saved)
                return Describe(saved, state.Revision) with { ArtifactPath = Path.Combine(RunDirectory(root, record.RunId), "result.json") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var closed = new PregelEngine(new FilePregelCheckpointStore(Path.Combine(root, "checkpoints")))
                .CloseStoppedRunAsync(new(request.ChildRunId), new("owner_exited", "执行进程退出，子图运行中断"), timeout.Token)
                .AsTask().GetAwaiter().GetResult();
            if (closed == null) return AutomationRunResult.Failed("子图进程退出且未发现检查点");
            return Describe(FromCheckpoint(request.ChildRunId, closed.Checkpoint), state.Revision);
        }
        catch (Exception error)
        {
            return AutomationRunResult.Failed("无法读取子图的持久状态：" + error.Message);
        }
    }

    private void EnsureSameRequest(PregelMutationExecutionRequest request)
    {
        if (request.ChildRunId != _request.ChildRunId || request.GraphFingerprint != _request.GraphFingerprint
            || request.RootGraphFingerprint != _request.RootGraphFingerprint || !request.MutationPath.SequenceEqual(_request.MutationPath))
            throw new InvalidDataException("持久化子图与本次请求不一致，未重新执行流程");
    }

    private async Task<RunState> ReadStateAsync(string runId, CancellationToken token) =>
        JsonSerializer.Deserialize<RunState>(await File.ReadAllTextAsync(StateFile(_root, runId), token).ConfigureAwait(false), Json)
            ?? throw new InvalidDataException("子图运行记录损坏");
    private Task WriteStateAsync(string runId, RunState state) => WriteAtomicAsync(StateFile(_root, runId), JsonSerializer.Serialize(state, Json));
    private static async Task WriteAtomicAsync(string file, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file + ".tmp", value, new UTF8Encoding(false), CancellationToken.None).ConfigureAwait(false);
        File.Move(file + ".tmp", file, true);
    }
    private static string InterruptContent(string reason, PregelEncodedValue? payload) => reason
        + (payload == null ? "" : "\n\n" + Encoding.UTF8.GetString(payload.Data));
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string StateFile(string root, string id) => Path.Combine(RunDirectory(root, id), "subgraph.json");
    private static string RunDirectory(string root, string id) => Path.Combine(root, SafeSegment(id));
    private static string SafeSegment(string id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..")
        && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !id.Contains('/') && !id.Contains('\\')
        ? id : throw new InvalidDataException("无效子图存储标识");
    private sealed record RunState(PregelMutationExecutionRequest Request, int Revision, bool AbandonRequested = false, PregelMutationExecutionResult? Result = null);
}
