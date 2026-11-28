namespace Heron.Pregel;

/// <summary>The compiled mutation-rule path from the installed root graph, independent of invocation identity.</summary>
public sealed record PregelMutationScope(string RootGraphFingerprint, string[] MutationPath);

/// <summary>A complete child graph invocation. Identity and placement survive parent retries and reconnections.</summary>
public sealed record PregelMutationExecutionRequest(
    string ParentRunId,
    string NodeId,
    string InvocationId,
    string ChildRunId,
    string[] MutationPath,
    PregelEncodedValue Input,
    string Target,
    string RootGraphFingerprint,
    string GraphFingerprint)
{
    public PregelEncodedValue? ResumeValue { get; init; }
    /// <summary>The child's current interrupt id, when explicitly approving an interrupt without a value.</summary>
    public string? ResumeInterruptId { get; init; }
    public PregelResourceContext? ParentResourceContext { get; init; }
    public TimeSpan? ResourceQueueTimeout { get; init; }
    public PregelResourceAdmission? ResourceAdmission { get; init; }
}

public sealed record PregelMutationInterrupt(string InterruptId, string Reason, PregelEncodedValue? Payload);

/// <summary>Result of one mutation child; its runner owns the checkpoints and channels.</summary>
public sealed record PregelMutationExecutionResult(string ChildRunId, PregelRunStatus Status,
    PregelEncodedValue? Output = null, PregelError? Error = null, PregelMutationInterrupt? Interrupt = null);

public interface IPregelMutationRunner
{
    /// <summary>
    /// Runs or reconnects to the stable child id and forwards native child events to observer.
    /// Cancellation requests child cancellation; the runner must follow its actual stop/finalization result.
    /// A transport disconnect is not proof that the child failed or stopped.
    /// </summary>
    ValueTask<PregelMutationExecutionResult> ExecuteAsync(PregelMutationExecutionRequest request,
        IPregelRunObserver observer, CancellationToken cancellationToken, CancellationToken finalizationCancellationToken);
}

/// <summary>A locally installed executable child template, resolved without running a node.</summary>
public sealed class PregelMutationTarget
{
    internal PregelMutationTarget(PregelMutationRuntime runtime) => Runtime = runtime;
    internal PregelMutationRuntime Runtime { get; }
    public CompiledPregelGraph Compiled => Runtime.Template;
    public PregelGraphDefinition Definition => Compiled.Definition;
    public string InputCodecId => Runtime.Definition.InputCodecId;
    public string OutputCodecId => Runtime.Definition.OutputCodecId;
}

public static class PregelMutations
{
    /// <summary>Resolves executable bindings from an installed root; a topology JSON document alone is not executable.</summary>
    public static PregelMutationTarget Resolve(CompiledPregelGraph root, PregelMutationExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(request);
        if (root.Definition.Fingerprint != request.RootGraphFingerprint)
            throw new PregelException("subgraph_root_mismatch", "The installed root graph differs from the invoking graph.");
        if (request.MutationPath is not { Length: > 0 })
            throw new PregelException("subgraph_path_missing", "A child graph requires its compiled mutation-rule path.");
        var graph = root;
        PregelMutationRuntime? runtime = null;
        foreach (var id in request.MutationPath)
        {
            if (!graph.Mutations.TryGetValue(id, out runtime))
                throw new PregelException("subgraph_path_missing", $"Mutation rule '{id}' is not installed at this graph path.");
            graph = runtime.Template;
        }
        if (graph.Definition.Fingerprint != request.GraphFingerprint)
            throw new PregelException("subgraph_fingerprint_mismatch", "The installed child graph differs from the invoking graph.");
        if (runtime!.Definition.InputCodecId != request.Input?.CodecId)
            throw new PregelException("mutation_input_codec", "Mutation input codec changed.");
        return new(runtime);
    }
}
