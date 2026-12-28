using System.Text.Json;

namespace Heron.Pregel;

public sealed partial class PregelEngine
{
    private readonly AsyncLocal<(PregelMutationExecutionRequest Request, PregelNodeContext Parent)?> _mutationDispatch = new();

    /// <summary>Reads the committed topology, including expansion instances, without executing any nodes.</summary>
    public async ValueTask<PregelGraphDefinition> GetRunGraphAsync(CompiledPregelGraph graph, PregelRunId runId,
        CancellationToken token = default)
    {
        var checkpoint = await _store.LoadLatestAsync(runId, token).ConfigureAwait(false)
            ?? throw new PregelException("run_not_found", runId.Value);
        EnsureGraphMatches(graph, checkpoint);
        return PregelMutationGraph.Restore(graph, checkpoint).Definition;
    }

    /// <summary>
    /// Executes the resolved child with its stable id after the caller has selected this engine.
    /// Calling again after completion reads its encoded result without repeating the child body.
    /// </summary>
    public async ValueTask<PregelMutationExecutionResult> RunMutationAsync(CompiledPregelGraph root,
        PregelMutationExecutionRequest request, PregelRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        var definition = PregelMutations.Resolve(root, request);
        var selected = options ?? new PregelRunOptions();
        selected = selected with
        {
            InterruptBefore = null, InterruptAfter = null,
            MutationScope = new(request.RootGraphFingerprint, request.MutationPath.ToArray()),
            InheritedResourceContext = request.ParentResourceContext ?? selected.InheritedResourceContext,
            ResourceQueueTimeout = request.ResourceQueueTimeout ?? selected.ResourceQueueTimeout,
            ResourceAdmission = request.ResourceAdmission ?? selected.ResourceAdmission
        };
        var parent = _mutationDispatch.Value is { } dispatch && ReferenceEquals(dispatch.Request, request)
            ? dispatch.Parent : null;
        return await RunLocalMutationAsync(definition.Runtime, new PregelRunId(request.ChildRunId), request.Input,
            selected, cancellationToken, request.ResumeValue, request.ResumeInterruptId, parent).ConfigureAwait(false);
    }

    private async ValueTask<PregelMutationExecutionResult> RunLocalMutationAsync(PregelMutationRuntime runtime,
        PregelRunId id, PregelEncodedValue input, PregelRunOptions options, CancellationToken token,
        PregelEncodedValue? resumeValue, string? resumeInterruptId = null, PregelNodeContext? parent = null)
    {
        var graph = runtime.Template;
        var checkpoint = await _store.LoadLatestAsync(id, CancellationToken.None).ConfigureAwait(false);
        if (checkpoint is null)
        {
            if (parent is null && (resumeValue != null || resumeInterruptId != null))
                throw new PregelException("run_not_found", $"Child '{id.Value}' has no state to resume.");
            var variables = runtime.Bind(input);
            var started = parent is { Reexecution: { } origin }
                ? await StartDerivedMutationAsync(graph, id, variables, options, parent, origin, token).ConfigureAwait(false)
                : await StartAsync(graph, id, variables, options, token).ConfigureAwait(false);
            return ToMutationResult(runtime, started);
        }

        EnsureGraphMatches(graph, checkpoint);
        if (checkpoint.Status == PregelRunStatus.Completed)
            parent?.Notify("node.reused", nameof(PregelInvocationOutcome.Succeeded), new { SourceRunId = id.Value });

        PregelRunResult result;
        if (checkpoint.Status == PregelRunStatus.Interrupted && checkpoint.Interrupt is { } interrupt)
        {
            if (resumeInterruptId != null && resumeInterruptId != interrupt.InterruptId)
                throw new PregelException("interrupt_id_mismatch", "The child interrupt has changed.");
            // Parent-driven children without a resume value stay at their durable interrupt.
            if (resumeValue is { } resume && (parent != null || !token.IsCancellationRequested))
                result = await ResumeWithValueAsync(graph, id, interrupt.InterruptId, resume,
                    new MutationResumeCodec(resume.CodecId), options, token).ConfigureAwait(false);
            else if (resumeInterruptId != null || (parent is null && token.IsCancellationRequested))
                result = await ResumeAsync(graph, id, interrupt.InterruptId, options, token).ConfigureAwait(false);
            else
                result = new(checkpoint.Status, id, checkpoint.CheckpointId, checkpoint, checkpoint.Error, interrupt);
        }
        else result = await ResumeAsync(graph, id, options, token).ConfigureAwait(false);

        return ToMutationResult(runtime, result);
    }

    private static PregelMutationExecutionResult ToMutationResult(PregelMutationRuntime runtime, PregelRunResult result) =>
        new(result.RunId.Value, result.Status,
            result.Status == PregelRunStatus.Completed ? runtime.Result(result) : null, result.Error,
            result.Interrupt is { } interrupt ? new(interrupt.InterruptId, interrupt.Reason, interrupt.Payload?.Copy()) : null);

    private sealed class MutationResumeCodec(string id) : ICheckpointCodec<PregelEncodedValue>
    {
        public string CodecId => id;
        public byte[] Encode(PregelEncodedValue value) => value.Data;
        public PregelEncodedValue Decode(ReadOnlySpan<byte> bytes) => new(id, bytes.ToArray());
    }

    private async ValueTask ExecuteMutationInstanceAsync(PregelMutationInstanceRuntime instance,
        PregelNodeContext context, PregelRunOptions options, CancellationToken token)
    {
        if (instance.Instance.SkipReason is { } reason)
        {
            context.MutationSkipReason = reason;
            return;
        }
        var graph = instance.Mutation.Template;
        var id = instance.Instance.ChildRunId;
        var scope = options.MutationScope ?? new(context.Checkpoint.GraphFingerprint, []);
        var childScope = scope with { MutationPath = [.. scope.MutationPath, instance.Mutation.Definition.Id] };
        if (!string.IsNullOrWhiteSpace(instance.Instance.Target))
        {
            var runner = options.MutationRunner ?? throw new PregelException("mutation_runner_missing",
                $"Child '{instance.Instance.Key}' targets '{instance.Instance.Target}', but no mutation runner is configured.");
            var request = new PregelMutationExecutionRequest(context.RunId.Value, context.NodeId.Value,
                context.InvocationId.Value, id.Value, childScope.MutationPath, instance.Instance.Input.Copy(),
                instance.Instance.Target, childScope.RootGraphFingerprint, graph.Definition.Fingerprint)
                {
                    ResumeValue = context.EncodedResume,
                    ParentResourceContext = PregelResourceScope.Current?.Lease.Context ?? options.InheritedResourceContext,
                    ResourceQueueTimeout = options.ResourceQueueTimeout
                };
            // A runner calling back into this engine can preserve parent-driven replay and derived ancestry.
            var previous = _mutationDispatch.Value;
            _mutationDispatch.Value = (request, context);
            PregelMutationExecutionResult childResult;
            try
            {
                childResult = await runner.ExecuteAsync(request, new MutationObserver(context), token,
                    options.FinalizationCancellationToken).ConfigureAwait(false);
            }
            finally { _mutationDispatch.Value = previous; }
            if (childResult.ChildRunId != id.Value)
                throw new PregelException("subgraph_run_mismatch", "The mutation runner returned another child run's result.");
            ApplyMutationResult(instance, context, childResult);
            return;
        }
        var files = new FilePregelRunObserver(Path.Combine(context.WorkingDirectory, "instances"));
        var observer = new CompositePregelRunObserver(files, new MutationObserver(context));
        var childOptions = options with
        {
            Observer = observer, InterruptBefore = null, InterruptAfter = null, MutationScope = childScope,
            ResourceAdmission = null, ManualSkip = null
        };
        var result = await RunLocalMutationAsync(instance.Mutation, id, instance.Instance.Input, childOptions, token,
            context.EncodedResume, parent: context).ConfigureAwait(false);
        ApplyMutationResult(instance, context, result);
    }

    private async ValueTask<PregelRunResult> StartDerivedMutationAsync(CompiledPregelGraph graph, PregelRunId id,
        PregelVariables variables, PregelRunOptions options, PregelNodeContext parent, PregelReexecutionOrigin origin,
        CancellationToken token)
    {
        // New descendants still belong to the derived execution, including when expansion itself reruns.
        var initial = CreateInitialCheckpoint(graph, id, variables.Encode(graph));
        var rules = PregelMutexRules.Resolve(graph, initial);
        initial = initial with
        {
            MutexKeys = rules.Select(x => x.Key).ToArray(),
            MutexLimits = PregelMutexRules.Limits(rules),
            WorkingDirectory = ResolveWorkingDirectory(id, options.Observer),
            Reexecution = new(parent.RunId, parent.Checkpoint.CheckpointId, PregelReexecutionMode.FromNode,
                [graph.Definition.EntryNode], [], origin.WorkspaceRunId, 0)
        };
        await _store.CreateRunAsync(initial, CancellationToken.None).ConfigureAwait(false);
        return await RunToStopAsync(graph, initial, options, token).ConfigureAwait(false);
    }

    private static void ApplyMutationResult(PregelMutationInstanceRuntime instance, PregelNodeContext context,
        PregelMutationExecutionResult result)
    {
        if (result.Status == PregelRunStatus.Interrupted)
        {
            context.Emit(new PregelCommand.Interrupt(result.Interrupt?.Reason ?? result.Error?.Message ?? "Child run is interrupted.",
                result.Interrupt?.Payload?.Copy()));
            return;
        }
        if (result.Status == PregelRunStatus.Cancelled) throw new MutationCancelledException(result.Error?.Message ?? "Mutation instance cancelled.");
        if (result.Status != PregelRunStatus.Completed)
            throw new PregelException(result.Error?.Code ?? "mutation_instance_failed", result.Error?.Message ?? instance.Instance.Key);
        var output = result.Output;
        if (output == null || output.CodecId != instance.Mutation.Definition.OutputCodecId)
            throw new PregelException("mutation_output_codec", "The child result does not match its compiled output codec.");
        context.MutationSkipReason = instance.Mutation.SkipReason(output);
        context.Emit(new PregelCommand.MutationResult(instance.PlanId, instance.Instance.Key, output));
    }

    private sealed class MutationCancelledException(string message) : Exception(message);

    private sealed class MutationObserver(PregelNodeContext parent) : IPregelRunObserver
    {
        public string? GetRunDirectory(PregelRunId runId) => runId == parent.RunId ? parent.WorkingDirectory : null;

        public void OnEvent(PregelRunEvent value) => parent.Notify("subgraph.event", value.Message, value);
    }

    internal Action<PregelRunId, long>? RunGraphRestored { get; init; }

    private CompiledPregelGraph RestoreRunGraph(CompiledPregelGraph graph, PregelCheckpoint checkpoint)
    {
        var restored = PregelMutationGraph.Restore(graph, checkpoint);
        RunGraphRestored?.Invoke(checkpoint.RunId, checkpoint.RunGraphRevision);
        return restored;
    }

    private (PregelCheckpoint Checkpoint, CompiledPregelGraph Graph) ApplyMutationBarrier(
        CompiledPregelGraph graph, PregelCheckpoint next,
        IReadOnlyDictionary<PregelInvocationId, PregelPendingOutcome> outcomes, int limit)
    {
        if (!outcomes.Values.Any(x => x.Outcome.CommittedCommands
            .Any(c => c is PregelCommand.Mutate or PregelCommand.MutationResult or PregelCommand.CompleteMutation))) return (next, graph);
        var plans = next.Mutations.Select(x => x.Copy()).ToList();
        var sends = next.PendingSends.ToList();
        var revision = next.RunGraphRevision;
        foreach (var outcome in outcomes.Values.OrderBy(x => x.Invocation.Path, PregelPathComparer.Instance))
        {
            foreach (var command in outcome.Outcome.CommittedCommands)
            {
                switch (command)
                {
                    case PregelCommand.Mutate expansion:
                        if (plans.Any(x => x.Id == expansion.Plan.Id || x.MutationId == expansion.Plan.MutationId && !x.Completed))
                            throw new PregelException("mutation_conflict", expansion.Plan.MutationId);
                        if (plans.Sum(x => (long)x.Instances.Count) + expansion.Plan.Instances.Count > limit)
                            throw new PregelException("mutation_instance_limit", "Run expansion instance limit exceeded.");
                        if (!graph.Mutations.TryGetValue(expansion.Plan.MutationId, out var runtime)
                            || runtime.Definition.Entry != outcome.Invocation.NodeId)
                            throw new PregelException("mutation_source", "Only the compiled expansion node may submit this mutation.");
                        plans.Add(expansion.Plan.Copy()); revision++;
                        var start = expansion.Plan.Instances.Count == 0 ? new[] { runtime.Definition.Join }
                            : expansion.Plan.Mode == PregelMutationMode.Sequential ? new[] { expansion.Plan.Instances[0].NodeId }
                            : expansion.Plan.Instances.Select(x => x.NodeId).ToArray();
                        for (var i = 0; i < start.Length; i++)
                            sends.Add(new(start[i], new(CheckpointCodecs.Unit.CodecId, CheckpointCodecs.Unit.Encode(default)), expansion.Plan.ParentPath, i));
                        break;
                    case PregelCommand.MutationResult result:
                        var index = plans.FindIndex(x => x.Id == result.PlanId);
                        if (index < 0 || !plans[index].Instances.Any(x => x.Key == result.Key && x.NodeId == outcome.Invocation.NodeId))
                            throw new PregelException("mutation_result_source", "Result does not belong to this instance.");
                        var results = plans[index].Results.ToDictionary(x => x.Key, x => x.Value.Copy(), StringComparer.Ordinal);
                        if (!results.TryAdd(result.Key, result.Result.Copy()))
                            throw new PregelException("mutation_duplicate_result", result.Key);
                        plans[index] = plans[index] with { Results = results };
                        break;
                    case PregelCommand.CompleteMutation complete:
                        var join = plans.FindIndex(x => x.Id == complete.PlanId);
                        if (join < 0 || graph.Mutations[plans[join].MutationId].Definition.Join != outcome.Invocation.NodeId
                            || plans[join].Results.Count != plans[join].Instances.Count(item => item.SkipReason is null))
                            throw new PregelException("mutation_join_incomplete", complete.PlanId);
                        plans[join] = plans[join] with { Completed = true };
                        break;
                }
            }
        }
        var expanded = next with { Mutations = plans.ToArray(), RunGraphRevision = revision, PendingSends = sends.ToArray() };
        if (revision == next.RunGraphRevision) return (expanded, graph);

        var view = RestoreRunGraph(graph, expanded);
        var values = expanded.ChannelValues.ToDictionary(x => x.Key, x => x.Value);
        var versions = expanded.ChannelVersions.ToDictionary(x => x.Key, x => x.Value);
        foreach (var channel in view.Channels.Values)
            if (!values.ContainsKey(channel.Definition.Id))
            { values.Add(channel.Definition.Id, channel.InitialValue.Copy()); versions.Add(channel.Definition.Id, 0); }
        return (expanded with { ChannelValues = values, ChannelVersions = versions }, view);
    }

    private static void PublishMutationGraph(CompiledPregelGraph graph, PregelCheckpoint checkpoint, IPregelRunObserver? observer)
    {
        if (checkpoint.Mutations.Count == 0) return;
        var view = graph.Definition;
        if (observer is PregelRunEventStream stream) stream.UpdateGraph(view);
        observer?.OnEvent(new(checkpoint.RunId, "mutation.committed", $"Execution graph revision {checkpoint.RunGraphRevision}",
            Data: new PregelMutationSnapshot(checkpoint.RunGraphRevision, view).ToJson()));
    }
}
