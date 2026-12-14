namespace Heron.Pregel;

/// <summary>The incoming value and the ordered results from a collection expansion.</summary>
public sealed record PregelMapResult<TState, TResult>(TState State, IReadOnlyList<TResult> Items);

internal sealed record PregelBranchTemplate<TItem, TResult>(
    CompiledPregelGraph Graph,
    PregelVariable<TItem> Input,
    Func<PregelRunResult, TResult> Read,
    Func<TResult, string?>? SkipReason)
{
    public Func<TItem, string?>? ItemSkipReason { get; init; }
}

internal interface IPregelResultSkip<TResult>
{
    void SkipIf(Func<TResult, string?> reason);
}

public sealed partial class PregelFlow<TInput, TCurrent>
{
    /// <summary>Runs the named expansion once per item and keeps the incoming value.</summary>
    public PregelFlow<TInput, TCurrent> ForEach<TItem>(string id, Func<TCurrent, IEnumerable<TItem>> items,
        Func<TItem, string> key, Func<PregelFlow<TItem, TItem>, PregelFlow<TItem, TItem>> body,
        PregelMutationMode mode = PregelMutationMode.Sequential) =>
        ForEach(id, BuildTemplate(id, body), SelectItems(items, key), mode);

    /// <summary>Runs a compiled graph directly for each item and keeps the incoming value.</summary>
    public PregelFlow<TInput, TCurrent> ForEach<TItem, TResult>(string id, Func<TCurrent, IEnumerable<TItem>> items,
        Func<TItem, string> key, PregelGraph<TItem, TResult> graph, PregelMutationMode mode = PregelMutationMode.Sequential,
        Func<TItem, string>? target = null, Func<TResult, string?>? skipIf = null) =>
        ForEach(id, BindTemplate(graph, skipIf), SelectItems(items, key, target), mode);

    private PregelFlow<TInput, TCurrent> ForEach<TItem, TResult>(string id, PregelBranchTemplate<TItem, TResult> template,
        Func<TCurrent, IReadOnlyList<PregelMutationItem<TItem>>> select, PregelMutationMode mode)
    {
        var (join, _) = Expand(id, template, select, mode, (_, _) => { });
        return new(_builder, _input, _current, _earlyReturns, join);
    }

    /// <summary>Collects executed item results in selection order and keeps the incoming value alongside them.</summary>
    public PregelFlow<TInput, PregelMapResult<TCurrent, TResult>> Map<TItem, TResult>(string id,
        Func<TCurrent, IEnumerable<TItem>> items, Func<TItem, string> key,
        Func<PregelFlow<TItem, TItem>, PregelFlow<TItem, TResult>> body,
        PregelMutationMode mode = PregelMutationMode.Sequential) =>
        Map(id, BuildTemplate(id, body), SelectItems(items, key), mode);

    /// <summary>Runs a compiled graph directly for each item and collects the results in selection order.</summary>
    public PregelFlow<TInput, PregelMapResult<TCurrent, TResult>> Map<TItem, TResult>(string id,
        Func<TCurrent, IEnumerable<TItem>> items, Func<TItem, string> key, PregelGraph<TItem, TResult> graph,
        PregelMutationMode mode = PregelMutationMode.Sequential, Func<TItem, string>? target = null,
        Func<TResult, string?>? skipIf = null) =>
        Map(id, BindTemplate(graph, skipIf), SelectItems(items, key, target), mode);

    private PregelFlow<TInput, PregelMapResult<TCurrent, TResult>> Map<TItem, TResult>(string id,
        PregelBranchTemplate<TItem, TResult> template, Func<TCurrent, IReadOnlyList<PregelMutationItem<TItem>>> select,
        PregelMutationMode mode)
    {
        var output = NextSlot<PregelMapResult<TCurrent, TResult>>($"map:{id}");
        var (join, _) = Expand(id, template, select, mode, (context, results) =>
            output.Write(context, new(_current.Read(context), results)));
        _current.DeclareRead(_builder, join);
        return new(_builder, _input, output, _earlyReturns, join);
    }

    internal static PregelVariable<TResult> BindChild<TResult>(PregelGraphBuilder builder,
        PregelGraph<TInput, TCurrent> graph, TInput value, TResult initial, Func<TCurrent, TResult> project)
    {
        var input = builder.Output("input", value);
        var start = new PregelFlow<TInput, TInput>(builder, input, new(builder, "flow:input", input), []);
        var child = start.Graph("execute", graph);
        var output = builder.Output("result", initial);
        child.Append("project", (context, _) =>
        {
            context.Write(output, project(child._current.Read(context)));
            return ValueTask.CompletedTask;
        });
        return output;
    }

    /// <summary>Runs a compiled child graph with the current value and passes on its result.</summary>
    public PregelFlow<TInput, TNext> Graph<TNext>(string id, PregelGraph<TCurrent, TNext> graph,
        Func<TCurrent, string>? target = null, string? title = null)
    {
        var template = BindTemplate(graph);
        var label = title ?? id;
        var output = NextSlot<TNext>($"graph:{id}");
        var (join, runtime) = Expand(id, template,
            value => [new("child", value, label) { Target = target?.Invoke(value) ?? "" }],
            PregelMutationMode.Sequential, (context, results) => output.Write(context, results.Single()), label);
        return new(_builder, _input, output, _earlyReturns, join, graphCall: runtime);
    }

    /// <summary>Records the immediately preceding Graph call as skipped when its result gives a reason.</summary>
    public PregelFlow<TInput, TCurrent> SkipIf(Func<TCurrent, string?> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (_graphCall is null) throw new InvalidOperationException("SkipIf must immediately follow Graph.");
        _graphCall.SkipIf(predicate);
        return new(_builder, _input, _current, _earlyReturns, _tail);
    }

    private PregelBranchTemplate<TItem, TResult> BuildTemplate<TItem, TResult>(string id,
        Func<PregelFlow<TItem, TItem>, PregelFlow<TItem, TResult>> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        PregelId.Validate(id, nameof(id));
        var conditions = new List<Func<TItem, string?>>();
        var start = PregelFlow<TItem, TItem>.Start($"{_builder.GraphId}/{id}", conditions);
        var end = body(start);
        if (end is null || !ReferenceEquals(start._builder, end._builder))
            throw new ArgumentException("The item body must return its final chain.", nameof(body));
        var tests = conditions.ToArray();
        var template = BindTemplate(end.Compile());
        return tests.Length == 0 ? template : template with
        {
            ItemSkipReason = item => tests.Select(test => test(item)).FirstOrDefault(reason => reason is not null)
        };
    }

    private static PregelBranchTemplate<TItem, TResult> BindTemplate<TItem, TResult>(
        PregelGraph<TItem, TResult> graph, Func<TResult, string?>? skipIf = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return new(graph.Compiled, graph.InputVariable, graph.Read, skipIf);
    }

    private (NodeRef<PregelUnit> Join, PregelMutationRuntime<TItem, TResult> Runtime) Expand<TItem, TResult>(
        string id, PregelBranchTemplate<TItem, TResult> template,
        Func<TCurrent, IReadOnlyList<PregelMutationItem<TItem>>> select, PregelMutationMode mode,
        Action<PregelNodeContext, IReadOnlyList<TResult>> publish, string? subgraphTitle = null)
    {
        PregelId.Validate(id, nameof(id));
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var entryId = new NodeId($"mutation:{id}:expand");
        var joinId = new NodeId($"mutation:{id}:join");
        var definition = new PregelMutationDefinition(id, entryId, joinId, mode,
            CheckpointCodecs.Default<TItem>().CodecId, CheckpointCodecs.Json<TResult>(allowNull: true).CodecId,
            template.Graph.Definition)
        {
            HasResultSkipCondition = template.SkipReason is not null,
            HasItemSkipCondition = template.ItemSkipReason is not null,
            IsSingleSubgraph = subgraphTitle is not null
        };
        var runtime = new PregelMutationRuntime<TItem, TResult>(definition, template.Graph, template.Input,
            template.Read, publish, template.SkipReason, template.ItemSkipReason);
        _builder.AddMutation(runtime);
        var entry = Append(entryId.Value, (context, _) =>
        {
            runtime.Plan(select(_current.Read(context)), context);
            return ValueTask.CompletedTask;
        });
        _builder.SetMetadata(entryId, subgraphTitle is null
            ? new($"待展开 {id}") { MutationId = id }
            : new(subgraphTitle) { MutationId = id, Subgraph = () => template.Graph.Definition });
        var join = _builder.Node(joinId.Value, (context, _) =>
        {
            runtime.Collect(context);
            return ValueTask.CompletedTask;
        });
        _builder.AddEdge(entry, join);
        if (subgraphTitle is null) _builder.SetMetadata(joinId, new($"汇合 {id}"));
        return (join, runtime);
    }

    private static Func<TCurrent, IReadOnlyList<PregelMutationItem<TItem>>> SelectItems<TItem>(
        Func<TCurrent, IEnumerable<TItem>> items, Func<TItem, string> key, Func<TItem, string>? target = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(key);
        return value => (items(value) ?? throw new PregelException("mutation_items_null", "The item selector returned null."))
            .Select(item => new PregelMutationItem<TItem>(key(item), item) { Target = target?.Invoke(item) ?? "" }).ToArray();
    }
}
