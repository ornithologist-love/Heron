namespace Heron.Pregel;

public sealed partial class PregelNodeContext
{
    private HashSet<string>? _childKeys;
    internal (PregelEngine Engine, PregelRunOptions Options)? ChildHost { get; set; }

    /// <summary>
    /// Runs a local graph defined during this invocation. A stable call key selects its own run.
    /// The plan factory runs only before the first checkpoint. Build must reconstruct the same
    /// topology from the saved plan and return an output owned by this builder.
    /// </summary>
    public ValueTask<TOutput> RunChildAsync<TPlan, TOutput>(string key, string graphId,
        Func<CancellationToken, ValueTask<TPlan>> define,
        Func<PregelGraphBuilder, TPlan, PregelVariable<TOutput>> build,
        CancellationToken token = default) where TPlan : notnull
    {
        var host = ChildHost ?? throw new PregelException("child_outside_node", "Only a running node can start a child.");
        PregelId.Validate(key, nameof(key));
        var keys = LazyInitializer.EnsureInitialized(ref _childKeys, () => new HashSet<string>(StringComparer.Ordinal));
        lock (keys)
        {
            if (keys.Count >= MaxMutationInstances)
                throw new PregelException("child_limit", "Too many children in a single invocation.");
            if (!keys.Add(key))
                throw new PregelException("duplicate_child_key", "Each child call must have a unique key within its invocation.");
        }
        return host.Engine.RunChildAsync(this, host.Options, key, graphId, define, build, token);
    }
}

public sealed partial class PregelEngine
{
    internal async ValueTask<TOutput> RunChildAsync<TPlan, TOutput>(PregelNodeContext parent,
        PregelRunOptions options, string key, string graphId, Func<CancellationToken, ValueTask<TPlan>> define,
        Func<PregelGraphBuilder, TPlan, PregelVariable<TOutput>> build, CancellationToken token) where TPlan : notnull
    {
        var id = new PregelRunId(PregelHash.Sha256("child:v1", parent.RunId.Value, parent.InvocationId.Value, key));
        var builder = new PregelGraphBuilder(graphId);
        var checkpoint = await GetStateAsync(id, token).ConfigureAwait(false);
        var codec = CheckpointCodecs.Default<TPlan>();
        const string planChannel = "child:plan";
        TPlan plan;
        if (checkpoint == null)
            plan = await define(token).ConfigureAwait(false);
        else
        {
            if (!checkpoint.ChannelValues.TryGetValue(new ChannelId(planChannel), out var saved) || saved.CodecId != codec.CodecId)
                throw new PregelException("child_plan_mismatch", "The saved child plan has an incompatible type.");
            plan = codec.Decode(saved.Data);
        }

        // The initial channel bytes participate in the fingerprint and the first atomic checkpoint.
        builder.LastValueChannel(planChannel, plan, codec);
        var output = build(builder, plan);
        var graph = builder.Compile();
        if (!graph.Channels.TryGetValue(output.Channel.Id, out var channel) || !ReferenceEquals(channel, output.Channel.Runtime))
            throw new PregelException("foreign_channel", "The child output must belong to its graph.");

        var files = new FilePregelRunObserver(Path.Combine(parent.WorkingDirectory, "instances"));
        var childOptions = options with
        {
            Observer = new CompositePregelRunObserver(files, new MutationObserver(parent)),
            InterruptBefore = null, InterruptAfter = null, ManualSkip = null, ResourceAdmission = null,
            MutationScope = null, MutationRunner = null
        };
        var result = checkpoint == null
            ? await StartAsync(graph, id, PregelVariables.Empty, childOptions, token).ConfigureAwait(false)
            : await ResumeAsync(graph, id, childOptions, token).ConfigureAwait(false);

        if (result.Status == PregelRunStatus.Cancelled)
            throw new MutationCancelledException(result.Error?.Message ?? "Child cancelled.");
        if (result.Status != PregelRunStatus.Completed)
            throw new PregelException(result.Error?.Code ?? "child_not_completed",
                result.Error?.Message ?? $"Child '{id.Value}' stopped with status {result.Status}.");
        return graph.Read(result, output);
    }
}
