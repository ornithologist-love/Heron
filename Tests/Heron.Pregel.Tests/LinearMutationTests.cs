namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-authoring.md")]
public sealed class LinearMutationTests
{
    [Fact]
    public async Task Map_WritesChildResultsInPlannedOrder_IntoCurrentValue()
    {
        var graph = Build(skip: false);
        var result = await graph.RunAsync(new(10, [-1]));
        result.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(result).Results.Should().Equal(24, 20, 22);
    }

    [Fact]
    public async Task Map_SkippedStage_LeavesStateUnchanged()
    {
        var graph = Build(skip: true);
        var result = await graph.RunAsync(new(10, [-1]));
        result.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(result).Results.Should().Equal(-1);
        result.Checkpoint.Mutations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(PregelMutationMode.Sequential)]
    [InlineData(PregelMutationMode.Parallel)]
    [Anchor("Docs/pregel-engine.md#mutation预编译规则与运行拓扑")]
    public async Task MutationProjection_IsRestoredOncePerRevision_ThroughResultsJoinAndSummary(PregelMutationMode mode)
    {
        var child = Pregel.Define<int>("projection-child").Then(Double).Compile();
        var graph = Pregel.Define<int[]>("projection-parent")
            .Map("items", items => items, item => item.ToString(), child, mode)
            .Then(Sum)
            .Then(Double)
            .Compile();
        var store = new InMemoryPregelCheckpointStore();
        var observer = new MutationCommits(store);
        var restores = new System.Collections.Concurrent.ConcurrentQueue<(PregelRunId Run, long Revision)>();
        var engine = new PregelEngine(store) { RunGraphRestored = (run, revision) => restores.Enqueue((run, revision)) };

        var result = await graph.RunAsync([3, 1, 2], new() { Engine = engine, Observer = observer });

        result.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(result).Should().Be(24);
        restores.Where(entry => entry.Run == result.RunId).Select(entry => entry.Revision).Should().Equal(0L, 1L);
        var (snapshot, committed) = observer.Events.Should().ContainSingle().Which;
        committed.RunGraphRevision.Should().Be(snapshot.Revision).And.Be(1);
        committed.Mutations.Single().Results.Should().BeEmpty();
        var rule = graph.Compiled.Definition.Mutations.Single();
        var plan = result.Checkpoint.Mutations.Single();
        plan.Completed.Should().BeTrue();
        plan.Results.Should().HaveCount(3);
        var instances = plan.Instances.Select(item => item.NodeId).ToArray();
        var expectedEdges = mode == PregelMutationMode.Sequential
            ? new[] { new PregelEdge(rule.Entry, instances[0]), new(instances[0], instances[1]),
                new(instances[1], instances[2]), new(instances[2], rule.Join) }
            : instances.SelectMany(node => new PregelEdge[] { new(rule.Entry, node), new(node, rule.Join) }).ToArray();
        snapshot.Graph.Edges.Where(edge => instances.Contains(edge.From) || instances.Contains(edge.To))
            .Should().BeEquivalentTo(expectedEdges);
        var history = await store.LoadHistoryAsync(result.RunId);
        var committedNodes = history.SelectMany(checkpoint => checkpoint.CommittedOutcomes)
            .DistinctBy(outcome => outcome.Invocation.LogicalInvocationId)
            .Select(outcome => outcome.Invocation.NodeId).ToArray();
        committedNodes.TakeLast(3).Should().Equal(rule.Join, Pregel.NodeId(Sum), Pregel.NodeId(Double));
        var committedInstances = committedNodes.Where(instances.Contains);
        if (mode == PregelMutationMode.Sequential) committedInstances.Should().Equal(instances);
        else committedInstances.Should().BeEquivalentTo(instances);
    }

    [Theory]
    [InlineData(PregelMutationMode.Sequential)]
    [InlineData(PregelMutationMode.Parallel)]
    [Anchor("Docs/pregel-engine.md#mutation预编译规则与运行拓扑")]
    public async Task Map_RunsBlankTargetsLocally_AndDispatchesEveryNonblankTarget(PregelMutationMode mode)
    {
        var child = Pregel.Define<int>("target-child").Then(Double).Compile();
        var graph = Pregel.Define<int[]>("target-parent")
            .Map("items", items => items, item => item.ToString(), child, mode,
                target: value => value switch { 1 => "", 2 => " ", 3 => Environment.MachineName, _ => "pool:workers" })
            .Compile();
        var runner = new RecordingMutationRunner(graph.Compiled);
        var store = new InMemoryPregelCheckpointStore();
        var result = await graph.RunAsync([1, 2, 3, 4], new() { Engine = new PregelEngine(store), MutationRunner = runner });

        result.Status.Should().Be(PregelRunStatus.Completed, result.Error?.Message);
        graph.Read(result).Items.Should().Equal(2, 4, 3, 4);
        runner.Requests.Select(request => request.Target).Should().BeEquivalentTo([Environment.MachineName, "pool:workers"]);
        runner.Requests.Should().OnlyContain(request => request.MutationPath.SequenceEqual(new[] { "items" }));
        foreach (var instance in result.Checkpoint.Mutations.Single().Instances)
        {
            var checkpoint = await store.LoadLatestAsync(instance.ChildRunId);
            (checkpoint != null).Should().Be(string.IsNullOrWhiteSpace(instance.Target));
        }
    }

    [Fact]
    [Anchor("Docs/pregel-engine.md#mutation预编译规则与运行拓扑")]
    public async Task NonblankTarget_RequiresMutationRunner_EvenForCurrentMachine()
    {
        var child = Pregel.Define<int>("target-child").Then(Double).Compile();
        var graph = Pregel.Define<int>("target-parent").Graph("child", child, _ => Environment.MachineName).Compile();
        var engine = new PregelEngine(new InMemoryPregelCheckpointStore());

        var result = await graph.RunAsync(7, new() { Engine = engine });

        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Error!.Code.Should().Be("mutation_runner_missing");
        var instance = result.Checkpoint.Mutations.Single().Instances.Single();
        (await engine.GetStateAsync(instance.ChildRunId)).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("pool:workers")]
    [Anchor("Docs/pregel-engine.md#mutation预编译规则与运行拓扑")]
    public async Task RunMutationAsync_ExecutesAndReplaysAfterCallerRoutes(string target)
    {
        const int input = 7;
        var steps = new CountingSteps();
        var child = Pregel.Define<int>("target-child").Then(steps.Double).Compile();
        var root = Pregel.Define<int>("target-parent").Graph("child", child).Compile().Compiled;
        var mutation = root.Definition.Mutations.Single();
        var codec = CheckpointCodecs.Default<int>();
        var request = new PregelMutationExecutionRequest("parent", mutation.Entry.Value, "invocation", "child-run",
            [mutation.Id], new(codec.CodecId, codec.Encode(input)), target, root.Definition.Fingerprint,
            mutation.Template.Fingerprint);
        var engine = new PregelEngine(new InMemoryPregelCheckpointStore());
        var result = await engine.RunMutationAsync(root, request);
        var replay = await engine.RunMutationAsync(root, request);

        result.Status.Should().Be(PregelRunStatus.Completed);
        CheckpointCodecs.Json<int>(allowNull: true).Decode(result.Output!.Data).Should().Be(input * 2);
        replay.Should().BeEquivalentTo(result);
        steps.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(true, "mutation_format_mismatch")]
    [InlineData(false, "mutation_template_mismatch")]
    [Anchor("Docs/pregel-engine.md#mutation预编译规则与运行拓扑")]
    public async Task Resume_RejectsIncompatiblePersistedMutationPlan(bool changeFormat, string errorCode)
    {
        var child = Pregel.Define<int>("restore-plan-child").Then(Double).Compile();
        var graph = Pregel.Define<int>("restore-plan-parent").Graph("child", child).Compile();
        var originalStore = new InMemoryPregelCheckpointStore();
        var original = await graph.RunAsync(7, new() { Engine = new PregelEngine(originalStore) });
        original.Status.Should().Be(PregelRunStatus.Completed, original.Error?.Message);
        var history = await originalStore.LoadHistoryAsync(original.RunId);
        var expanded = history.First(checkpoint => checkpoint.Mutations.Count > 0);
        var plan = expanded.Mutations.Single();
        var incompatible = changeFormat
            ? plan with { FormatVersion = plan.FormatVersion + 1 }
            : plan with { TemplateFingerprint = "different-template-fingerprint" };
        var store = new InMemoryPregelCheckpointStore();
        await store.CreateRunAsync(expanded with { ParentCheckpointId = null, Mutations = [incompatible] });
        var engine = new PregelEngine(store);

        var resume = () => engine.ResumeAsync(graph.Compiled, original.RunId).AsTask();

        (await resume.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be(errorCode);
    }

    private sealed class CountingSteps
    {
        public int Calls { get; private set; }
        public int Double(int value, PregelNodeContext context, CancellationToken token)
        {
            Calls++;
            return value * 2;
        }
    }

    private sealed class RecordingMutationRunner(CompiledPregelGraph root) : IPregelMutationRunner
    {
        public System.Collections.Concurrent.ConcurrentQueue<PregelMutationExecutionRequest> Requests { get; } = new();

        public ValueTask<PregelMutationExecutionResult> ExecuteAsync(PregelMutationExecutionRequest request,
            IPregelRunObserver observer, CancellationToken cancellationToken, CancellationToken finalizationCancellationToken)
        {
            Requests.Enqueue(request);
            var output = request.Input with { CodecId = PregelMutations.Resolve(root, request).OutputCodecId };
            return ValueTask.FromResult(new PregelMutationExecutionResult(request.ChildRunId, PregelRunStatus.Completed, output));
        }
    }

    private sealed class MutationCommits(InMemoryPregelCheckpointStore store) : IPregelRunObserver
    {
        public List<(PregelMutationSnapshot Snapshot, PregelCheckpoint Checkpoint)> Events { get; } = [];

        public void OnEvent(PregelRunEvent value)
        {
            if (value.Kind == "mutation.committed")
                Events.Add((PregelMutationSnapshot.FromJson(value.Data!.Value)!, store.LoadLatestAsync(value.RunId).Result!));
        }
    }

    private static PregelGraph<FlowState, FlowState> Build(bool skip)
    {
        var child = Pregel.Define<int>("double").Then(Double).Compile();
        return Pregel.Define<FlowState>("parent")
            .Stage("expand", "展开", stage => stage
                .Map("items", Plan, value => value.ToString(), child)
                .Then(Store), when: _ => !skip)
            .Compile();
    }

    private static int Double(int value, PregelNodeContext context, CancellationToken token) => value * 2;
    private static int Sum(PregelMapResult<int[], int> value, PregelNodeContext context, CancellationToken token) => value.Items.Sum();
    private static IEnumerable<int> Plan(FlowState state) => [state.Seed + 2, state.Seed, state.Seed + 1];

    private static FlowState Store(PregelMapResult<FlowState, int> result, PregelNodeContext context,
        CancellationToken token) => result.State with { Results = result.Items };

    private sealed record FlowState(int Seed, IReadOnlyList<int> Results);
}
