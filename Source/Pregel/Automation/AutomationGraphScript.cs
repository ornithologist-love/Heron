using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heron.Pregel;
using Heron.Pregel.Tooling;

namespace Heron.Pregel.Automation;

/// <summary>Shared persistent execution for graph-returning scripts and graph-backed templates.</summary>
[DisplayDescription("运行本地 CSX 流程")]
public sealed class AutomationGraphScript : IAutomationReviewTemplate, IAutomationInputSchemaConsumer, IAutomationReexecutionTemplate, IAutomationGraphTemplate
{
    public bool SupportsReexecution => true;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly DynamicPregelGraph _graph;
    private readonly PregelEngine _engine;
    private readonly string _root;
    private readonly string _path;
    private readonly Type? _inputType;
    private readonly Func<AutomationTask, object?>? _input;
    private readonly Func<AutomationTask, object?, AutomationRunResult>? _complete;
    private readonly string _failureSummary;
    private AutomationInputSchema? _inputSchema;
    internal bool WriteResultArtifact { private get; init; } = true;
    public AutomationGraphScript(string id, string path, string stateRoot, DynamicPregelGraph graph,
        Func<AutomationTask, object?>? input = null, Func<AutomationTask, object?, AutomationRunResult>? complete = null,
        string failureSummary = "脚本执行失败")
    {
        Id = id; _path = path; _graph = graph; _inputType = graph.InputType;
        _input = input; _complete = complete;
        _failureSummary = failureSummary;
        _inputSchema = _inputType is null ? null : AutomationInputSchema.Annotated(_inputType);
        _root = RunRoot(stateRoot, id);
        _engine = new PregelEngine(new FilePregelCheckpointStore(Path.Combine(_root, "checkpoints")));
    }

    void IAutomationInputSchemaConsumer.ConfigureInput(PregelInputSchema definition)
    {
        if (_inputSchema != null) _inputSchema = _inputSchema.WithDefinition(definition);
    }

    public static IAutomationTemplate Create(DynamicPregelGraph graph, string path, string id, string stateRoot) =>
        new AutomationGraphScript(id, path, stateRoot, graph);

    private object Input(AutomationTask task)
    {
        if (_inputSchema is { } schema) return schema.Read(task);
        return _inputType == typeof(string) ? task.Parameter("input")
            : AutomationScriptInput.Parse(task.Parameter("input")).Values.Deserialize(_inputType!, Json)
                ?? throw new InvalidDataException("输入不能为 null");
    }

    public string Id { get; }
    public CompiledPregelGraph CompiledGraph => _graph.Compiled;
    public IAutomationTemplate BindSubgraph(PregelMutationExecutionRequest request) =>
        new AutomationSubgraphScript(Id, _path, _root, _graph.Compiled, request);
    public string Title => Path.GetFileNameWithoutExtension(_path);
    public IReadOnlyList<AutomationField> Fields => _inputSchema?.Fields ?? (_inputType == null ? [] : [
        new("input", _inputType == typeof(string) ? "输入" : "输入 JSON", DisplayFieldKind.Multiline,
            _inputType == typeof(string) ? "" : "{}", Hint: "类型：" + _inputType.Name)]);
    public string? Validate(AutomationTask task)
    {
        try { if (_inputType != null) Input(task); return null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException) { return "输入格式不正确：" + ex.Message; }
    }
    public IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task) => AutomationStepTopology.FromGraph(_graph.Compiled.Definition);

    public async Task<AutomationRunResult> RunAsync(AutomationRunContext context, CancellationToken token)
    {
        if (context.Reexecution is { } request && context.ReexecutionSourceRunId is { } sourceId)
        {
            var sourceState = await SourceStateAsync(sourceId, token);
            var source = new PregelRunId(sourceState.RunId);
            var id = new PregelRunId(Guid.NewGuid().ToString("N"));
            // A derived run keeps the source's manual selection, so retrying part of a graph stays partial.
            var options = Options(context, sourceState);
            await _engine.CreateReexecutionAsync(_graph.Compiled, source, id, request, options, token);
            await WriteStateAsync(context, new(id.Value, 1)
                { SkipNodes = sourceState.SkipNodes, SkipStages = sourceState.SkipStages }, CancellationToken.None);
            var derived = await _graph.RestoreAsync(id, _engine, options, token);
            return await ExecuteAsync(context, derived, 1, () => derived.RunAsync(token), token);
        }
        var initial = new RunState("", 1)
        {
            SkipNodes = context.ManualSkip?.Nodes.Select(node => node.Value).Order(StringComparer.Ordinal).ToArray(),
            SkipStages = context.ManualSkip?.Stages.Order(StringComparer.Ordinal).ToArray()
        };
        var run = _graph.Prepare(_input != null ? _input(context.Task) : _inputType == null ? null : Input(context.Task),
            Options(context, initial));
        // Identity and the manual selection must be durable before any node can execute.
        await WriteStateAsync(context, initial with { RunId = run.Id.Value }, CancellationToken.None);
        return await ExecuteAsync(context, run, 1, () => run.RunAsync(token), token);
    }

    public async Task<PregelReexecutionPreview> PreviewReexecutionAsync(string sourceRunId, PregelReexecutionRequest request,
        CancellationToken token) =>
        await _engine.PreviewReexecutionAsync(_graph.Compiled, new PregelRunId((await SourceStateAsync(sourceRunId, token)).RunId), request,
            cancellationToken: token);

    // Every engine call of one automation run uses the selection saved with that run: the engine does not persist it.
    private PregelRunOptions Options(AutomationRunContext context, RunState state) =>
        new(Observer: context.Observer, FinalizationCancellationToken: context.FinalizationCancellationToken)
        {
            Engine = _engine, MutationRunner = new HostMutationRunner(_engine, _graph.Compiled, context.MutationRunner),
            ManualSkip = state.SkipNodes is { Length: > 0 } || state.SkipStages is { Length: > 0 }
                ? new((state.SkipNodes ?? []).Select(node => new NodeId(node)).ToHashSet(), (state.SkipStages ?? []).ToHashSet(),
                    AutomationManualSelection.SkipReason)
                : null
        };

    private async Task<RunState> SourceStateAsync(string automationRunId, CancellationToken token)
    {
        string json;
        try { json = await File.ReadAllTextAsync(StateFile(_root, automationRunId), token); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("原运行没有持久化的图记录，无法从检查点派生。", ex);
        }
        return JsonSerializer.Deserialize<RunState>(json) ?? throw new InvalidDataException("原运行的图记录损坏");
    }

    public async Task<AutomationRunResult> ReviewAsync(AutomationRunContext context, AutomationReview review,
        AutomationReviewDecision decision, CancellationToken token)
    {
        var state = JsonSerializer.Deserialize<RunState>(await File.ReadAllTextAsync(StateFile(context), token))
            ?? throw new InvalidDataException("脚本运行记录损坏");
        var runId = new PregelRunId(state.RunId);
        if (decision.Action is not (AutomationReviewAction.Abandon or AutomationReviewAction.Approve))
            throw new InvalidOperationException("普通 Graph 只支持确认继续或终止");
        if (review.Id.StartsWith("recovery-", StringComparison.Ordinal))
        {
            var closed = await _engine.CloseStoppedRunAsync(runId, new("run_stopped", review.Content), CancellationToken.None)
                ?? throw new InvalidOperationException("运行检查点不存在");
            return await FinishAsync(context, closed, state.Revision);
        }
        var run = await _graph.RestoreAsync(runId, _engine, Options(context, state), token);
        if (decision.Action == AutomationReviewAction.Abandon || state.AbandonRequested)
        {
            var stopped = state with { Revision = state.Revision + 1, AbandonRequested = true };
            await WriteStateAsync(context, stopped, CancellationToken.None);
            // A cancelled token enters Finally without executing ordinary nodes.
            return await ExecuteAsync(context, run, stopped.Revision, () => run.RunAsync(new CancellationToken(true)), token, abandoning: true);
        }
        Func<Task<PregelRunResult>> execute;
        if (run.Result?.Interrupt is { } interrupt)
        {
            if (interrupt.InterruptId != review.Id || Hash(Content(interrupt)) != decision.ContentHash)
                throw new InvalidOperationException("中断内容已经变化，请重新载入运行记录");
            execute = interrupt.Payload is { } payload
                ? () => run.ResumeWithValueAsync(interrupt.InterruptId, payload, token)
                : () => run.ResumeAsync(interrupt.InterruptId, token);
        }
        else throw new InvalidOperationException("流程不在人工确认节点，未重新执行流程");
        var revision = state.Revision + 1;
        await WriteStateAsync(context, state with { Revision = revision }, CancellationToken.None);
        return await ExecuteAsync(context, run, revision, execute, token);
    }

    private async Task<AutomationRunResult> ExecuteAsync(AutomationRunContext context, PregelRun run,
        int revision, Func<Task<PregelRunResult>> execute, CancellationToken token, bool abandoning = false)
    {
        PregelRunResult result;
        // Built-in graphs pass a display title, not a script path. Their AI base belongs to this run.
        var baseDirectory = Path.IsPathFullyQualified(_path)
            ? Path.GetDirectoryName(_path)!
            : Path.GetDirectoryName(StateFile(context))!;
        using (AutomationRuntime.EnterScriptScope(context.Task.Id, baseDirectory))
        {
            try { result = await execute(); }
            catch (Exception ex)
            {
                // Node failures already went through Finally inside the engine. An exception here is an
                // infrastructure error (store, scheduling): publish the failure; "continue" derives from the breakpoint.
                Serilog.Log.Warning(ex, "[Automation] graph run {RunId} stopped by an exception", run.Id);
                try
                {
                    result = await _engine.CloseStoppedRunAsync(run.Id,
                        new(ex is PregelException pregel ? pregel.Code : "run_exception", ex.Message), CancellationToken.None)
                        ?? throw new InvalidOperationException("运行检查点不存在");
                }
                catch (Exception closeError)
                {
                    Serilog.Log.Warning(closeError, "[Automation] could not close graph run {RunId}", run.Id);
                    return AutomationRunResult.Failed(ex.Message + "（运行状态未能落盘：" + closeError.Message + "）");
                }
            }
        }
        return await FinishAsync(context, result, revision, abandoning);
    }

    private async Task<AutomationRunResult> FinishAsync(AutomationRunContext context, PregelRunResult result, int revision,
        bool abandoning = false)
    {
        if (result.Status == PregelRunStatus.Interrupted && result.Interrupt is { } interrupt)
        {
            return PendingInterrupt(interrupt, revision, Path.GetFileName(_path));
        }
        if (result.Status == PregelRunStatus.Running)
            return AutomationRunResult.Failed(result.Error?.Message ?? "流程未结束即停止");
        if (abandoning && result.Status != PregelRunStatus.Failed)
            return AutomationRunResult.Cancelled("已终止本次，必要收尾已完成，后续正文未执行");
        if (result.Status == PregelRunStatus.Cancelled) return AutomationRunResult.Cancelled(result.Error?.Message ?? "已取消");
        if (result.Status != PregelRunStatus.Completed) return AutomationRunResult.Failed(result.Error?.Message ?? _failureSummary);
        if (!WriteResultArtifact || _graph.OutputType == typeof(PregelUnit))
            return _complete?.Invoke(context.Task, _graph.Read(result)) ?? AutomationRunResult.Succeeded("脚本执行完成");
        var output = Path.Combine(Path.GetDirectoryName(StateFile(context))!, "result.json");
        var value = _graph.Read(result);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false), CancellationToken.None);
        var completed = _complete?.Invoke(context.Task, value) ?? AutomationRunResult.Succeeded("脚本执行完成，结果已保存");
        return completed with { ArtifactPath = completed.ArtifactPath ?? output };
    }

    // No script evaluation is needed to find pending cleanup. This runs before templates are restored or scheduled.
    internal static AutomationRunResult? RecoverInterrupted(string stateRoot, string templateId, string runId)
    {
        // Legacy, non-graph templates need not use file-safe ids and have no graph run directory.
        if (!ValidTemplateId(templateId)) return null;
        var root = RunRoot(stateRoot, templateId);
        var file = StateFile(root, runId);
        RunState? state = null;
        try
        {
            string json;
            try { json = File.ReadAllText(file); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            state = JsonSerializer.Deserialize<RunState>(json) ?? throw new InvalidDataException("脚本运行记录损坏");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var engine = new PregelEngine(new FilePregelCheckpointStore(Path.Combine(root, "checkpoints")));
            var graphRunId = new PregelRunId(state.RunId);
            var checkpoint = engine.GetStateAsync(graphRunId, timeout.Token).AsTask().GetAwaiter().GetResult();
            if (checkpoint?.Interrupt is { } interrupt && checkpoint.Status == PregelRunStatus.Interrupted)
                return PendingInterrupt(interrupt, state.Revision, templateId);
            if (checkpoint != null && checkpoint.Status is not (PregelRunStatus.Completed or PregelRunStatus.Failed
                or PregelRunStatus.Cancelled or PregelRunStatus.Interrupted))
            {
                // The owner exited mid-run. Publish the failure;
                // "continue from failure" forks from the breakpoint.
                var closed = engine.CloseStoppedRunAsync(graphRunId, new("owner_exited", "客户端退出，运行中断"), timeout.Token)
                    .AsTask().GetAwaiter().GetResult();
                checkpoint = closed?.Checkpoint ?? checkpoint;
            }
            if (state.AbandonRequested && checkpoint?.Status is (PregelRunStatus.Completed or PregelRunStatus.Cancelled))
                return AutomationRunResult.Cancelled("已终止本次，必要收尾已完成，后续正文未执行");
            return checkpoint?.Status switch
            {
                PregelRunStatus.Failed => AutomationRunResult.Failed(checkpoint.Error?.Message ?? "流程执行失败"),
                PregelRunStatus.Cancelled => AutomationRunResult.Cancelled(checkpoint.Error?.Message ?? "已取消"),
                PregelRunStatus.Completed => AutomationRunResult.Succeeded("流程已执行完成"),
                _ => null
            };
        }
        catch (Exception ex)
        {
            // Unreadable durable state: report a failure. The checkpoint is untouched, so it can still be continued later.
            Serilog.Log.Warning(ex, "[Automation] could not reconcile graph run {RunId}", runId);
            return AutomationRunResult.Failed("无法读取运行的持久状态：" + ex.Message);
        }
    }

    private static AutomationRunResult PendingInterrupt(PregelInterruptState interrupt, int revision, string detail)
    {
        var content = Content(interrupt);
        return AutomationRunResult.AwaitingReview(new(interrupt.InterruptId, revision, interrupt.Reason, content,
            Hash(content), DateTimeOffset.UtcNow, detail) { CanRevise = false, ApproveLabel = "确认并继续" }, "流程等待人工确认");
    }

    private static string Content(PregelInterruptState interrupt) => interrupt.Reason +
        (interrupt.Payload is { } payload ? "\n\n" + Encoding.UTF8.GetString(payload.Data) : "");
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private string StateFile(AutomationRunContext context) => StateFile(_root, context.RunId);
    private static string StateFile(string root, string runId)
    {
        if (string.IsNullOrEmpty(runId) || runId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidOperationException("无效运行标识");
        return Path.Combine(root, runId, "run.json");
    }
    private static string RunRoot(string stateRoot, string id)
    {
        if (!ValidTemplateId(id))
            throw new InvalidOperationException("无效模板标识");
        return Path.Combine(stateRoot, "script-runs", id);
    }
    private static bool ValidTemplateId(string id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..")
        && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    private async Task WriteStateAsync(AutomationRunContext context, RunState state, CancellationToken token)
    {
        var file = StateFile(context);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file + ".tmp", JsonSerializer.Serialize(state), token);
        File.Move(file + ".tmp", file, true);
    }
    private sealed record RunState(string RunId, int Revision, bool AbandonRequested = false)
    {
        public string[]? SkipNodes { get; init; }
        public string[]? SkipStages { get; init; }
    }
}
