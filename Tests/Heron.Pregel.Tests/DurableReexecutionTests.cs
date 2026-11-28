namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md#手动继续与从节点重新运行")]
public sealed class DurableReexecutionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pregel-derived-tests-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private PregelEngine Engine() => new(new FilePregelCheckpointStore(_root));

    [Fact]
    public async Task SuccessfulPeerAndItsWrites_SurviveDerivedSeedAndEngineRecreation()
    {
        var calls = 0;
        var fail = true;
        var b = new PregelGraphBuilder("durable-peer");
        var value = b.LastValueChannel("value", 0);
        var start = b.Node("start", (_, _) => ValueTask.CompletedTask);
        var peer = b.Node("peer", (c, _) => { calls++; c.Write(value, 7); return ValueTask.CompletedTask; });
        var retry = b.Node("retry", (_, _) => fail ? throw new IOException("synthetic") : ValueTask.CompletedTask);
        var join = b.Node("join", (c, _) => { c.Read(value).Should().Be(7); return ValueTask.CompletedTask; });
        var graph = b.SetEntry(start).AddEdge(start, peer).AddEdge(start, retry).AddEdge(peer, join).AddEdge(retry, join).Compile();
        var source = await Engine().StartAsync(graph);
        source.Status.Should().Be(PregelRunStatus.Failed);
        var original = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).ToDictionary(x => x, File.ReadAllText);
        var derived = new PregelRunId("derived-peer");
        var preview = await Engine().PreviewReexecutionAsync(graph, source.RunId, new(PregelReexecutionMode.Continue, []));
        preview.ReplayedNodes.Should().Contain(peer.Id);
        await Engine().CreateReexecutionAsync(graph, source.RunId, derived, new(PregelReexecutionMode.Continue, []));
        fail = false;
        (await Engine().ResumeAsync(graph, derived)).Status.Should().Be(PregelRunStatus.Completed);
        calls.Should().Be(1, "the successful peer is durably seeded before the derived run starts");
        foreach (var file in original) File.ReadAllText(file.Key).Should().Be(file.Value, "the source run is immutable");
    }

    [Fact]
    public async Task FromNode_RestoresPreNodeState_AfterStoreRecreation()
    {
        var prefixCalls = 0;
        var observed = new List<int>();
        var b = new PregelGraphBuilder("durable-from-node");
        var value = b.LastValueChannel("value", 0);
        var first = b.Node("first", (c, _) => { prefixCalls++; c.Write(value, 7); return ValueTask.CompletedTask; });
        var middle = b.Node("middle", (c, _) => { observed.Add(c.Read(value)); c.Write(value, c.Read(value) + 10); return ValueTask.CompletedTask; });
        var last = b.Node("last", (c, _) => { c.Read(value).Should().Be(17); return ValueTask.CompletedTask; });
        var graph = b.SetEntry(first).AddEdge(first, middle).AddEdge(middle, last).Compile();
        var source = await Engine().StartAsync(graph);
        source.Status.Should().Be(PregelRunStatus.Completed);
        var derived = new PregelRunId("from-middle");
        await Engine().CreateReexecutionAsync(graph, source.RunId, derived, new(PregelReexecutionMode.FromNode, [middle.Id]));
        (await Engine().ResumeAsync(graph, derived)).Status.Should().Be(PregelRunStatus.Completed);
        observed.Should().Equal(new[] { 7, 7 }, "reexecution uses the selected barrier's state, not final state");
        prefixCalls.Should().Be(1);
    }

    [Fact]
    public async Task CancelledBody_ContinuesInNewRun_WithoutRepeatingCommittedPrefix()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var cancelBody = true;
        var b = new PregelGraphBuilder("cancelled-derived");
        var first = b.Node("first", (_, _) => { calls++; return ValueTask.CompletedTask; });
        var second = b.Node("second", (_, _) => { if (cancelBody) { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); } return ValueTask.CompletedTask; });
        var graph = b.SetEntry(first).AddEdge(first, second).Compile();
        var source = await Engine().StartAsync(graph, cancellation.Token);
        source.Status.Should().Be(PregelRunStatus.Cancelled);
        var derived = new PregelRunId("derived-cancelled");
        await Engine().CreateReexecutionAsync(graph, source.RunId, derived, new(PregelReexecutionMode.Continue, []));
        cancelBody = false;
        (await Engine().ResumeAsync(graph, derived)).Status.Should().Be(PregelRunStatus.Completed);
        calls.Should().Be(1);
        (await Engine().GetStateAsync(source.RunId))!.Status.Should().Be(PregelRunStatus.Cancelled);
    }

    [Fact]
    public async Task LocalMutexWithQueueTimeout_DoesNotPersistAdmissionOrAddADerivedLock()
    {
        var builder = new PregelGraphBuilder("local-mutex-checkpoints").MutexRules(typeof(LocalMutex));
        var node = builder.Node("node", static (_, _) => ValueTask.CompletedTask);
        var graph = builder.SetEntry(node).Compile();
        var store = new FilePregelCheckpointStore(_root);
        var engine = new PregelEngine(store);
        var options = new PregelRunOptions
        {
            ResourceCoordinator = new PregelLocalResourceCoordinator(),
            ResourceQueueTimeout = TimeSpan.FromSeconds(10)
        };
        var source = await engine.StartAsync(graph, options);
        source.Status.Should().Be(PregelRunStatus.Completed);
        var derived = new PregelRunId("derived-local-mutex");
        var fork = await engine.CreateReexecutionAsync(graph, source.RunId, derived,
            new(PregelReexecutionMode.FromNode, [node.Id]), options);
        fork.MutexKeys.Should().Equal("mock:exclusive");
        (await engine.ResumeAsync(graph, derived, options)).Status.Should().Be(PregelRunStatus.Completed);

        foreach (var runId in new[] { source.RunId, derived })
        {
            var history = await store.LoadHistoryAsync(runId);
            history.Should().NotContain(checkpoint =>
                checkpoint.CheckpointId.Value.StartsWith("resource-admission-", StringComparison.Ordinal)
                || checkpoint.CheckpointId.Value.StartsWith("resource-granted-", StringComparison.Ordinal)
                || checkpoint.CheckpointId.Value.StartsWith("resource-released-", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task RemoteMutex_UsesSuppliedFirstAdmission_WithoutResourceCheckpoints()
    {
        var builder = new PregelGraphBuilder("remote-mutex-checkpoints").MutexRules(typeof(LocalMutex));
        var node = builder.Node("node", static (_, _) => ValueTask.CompletedTask);
        var graph = builder.SetEntry(node).Compile();
        var store = new FilePregelCheckpointStore(_root);
        var coordinator = new RecordingCoordinator();
        var admission = new PregelResourceAdmission("mock-dispatch-admission", DateTimeOffset.UtcNow.AddMinutes(1));
        var result = await new PregelEngine(store).StartAsync(graph, new PregelRunOptions
        {
            ResourceCoordinator = coordinator,
            ResourceQueueTimeout = TimeSpan.FromSeconds(5),
            ResourceAdmission = admission
        });

        result.Status.Should().Be(PregelRunStatus.Completed);
        coordinator.Requests.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new PregelResourceRequest(admission.RequestId, result.RunId.Value,
                [new("mock:exclusive", 1)], null, admission.QueueDeadlineUtc));
        var history = await store.LoadHistoryAsync(result.RunId);
        history.Should().NotContain(checkpoint =>
            checkpoint.CheckpointId.Value.StartsWith("resource-admission-", StringComparison.Ordinal)
            || checkpoint.CheckpointId.Value.StartsWith("resource-granted-", StringComparison.Ordinal)
            || checkpoint.CheckpointId.Value.StartsWith("resource-released-", StringComparison.Ordinal));
    }

    private sealed class RecordingCoordinator : IPregelResourceCoordinator
    {
        public List<PregelResourceRequest> Requests { get; } = [];

        public ValueTask<IPregelResourceLease> AcquireAsync(PregelResourceRequest request,
            Action<IReadOnlyList<PregelResourceWaitState>> waiting, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return ValueTask.FromResult<IPregelResourceLease>(new Lease(new("mock-remote", request.RequestId)));
        }

        private sealed record Lease(PregelResourceContext Context) : IPregelResourceLease
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [MutexRule("mock:exclusive")]
    private sealed class LocalMutex;

    [Theory]
    [InlineData(PregelMutationMode.Sequential)]
    [InlineData(PregelMutationMode.Parallel)]
    public async Task NativeMutationContinue_RestoresChildProgress_AndPreservesCompletedInstances(PregelMutationMode mode)
    {
        var flow = new MutationFlow();
        var child = Pregel.Define<int>("child").Then(flow.Prepare).Then(flow.Finish).Compile();
        var graph = Pregel.Define<int>("parent").Then(MutationFlow.Input)
            .Map("items", MutationFlow.Select, value => value.ToString(), child, mode)
            .Compile();
        var source = await graph.Prepare(0, new() { Engine = Engine() }).RunAsync();
        source.Status.Should().Be(PregelRunStatus.Failed);
        var derived = new PregelRunId("derived-mutation");
        await Engine().CreateReexecutionAsync(graph.Compiled, source.RunId, derived, new(PregelReexecutionMode.Continue, []));
        flow.Fail = false;
        var completed = await Engine().ResumeAsync(graph.Compiled, derived);
        completed.Status.Should().Be(PregelRunStatus.Completed);
        var output = graph.Read(completed);
        output.Items.Should().Equal(1, 2);
        output.State.Should().Be(0);
        flow.Prepared[1].Should().Be(1);
        flow.Prepared[2].Should().Be(1, "the failed child continues after its own committed prefix");
        flow.Finished[1].Should().Be(1, "the completed child is reused");
        flow.Finished[2].Should().Be(2);
        (await Engine().GetStateAsync(source.RunId))!.Status.Should().Be(PregelRunStatus.Failed);
    }

    [Fact]
    public async Task TargetedMutationRoutedBackToEngine_CanRerunFromAnInternalNode()
    {
        var flow = new MutationFlow { Fail = false };
        var child = Pregel.Define<int>("local-child").Then(flow.Prepare).Then(flow.Finish).Compile();
        var graph = Pregel.Define<int>("local-parent").Graph("child", child, target: _ => Environment.MachineName).Compile();
        var engine = Engine();
        var options = new PregelRunOptions(Observer: new FilePregelRunObserver(Path.Combine(_root, "logs")))
        {
            Engine = engine,
            MutationRunner = new LocalMutationRunner(engine, graph.Compiled)
        };
        var source = await graph.RunAsync(1, options);
        source.Status.Should().Be(PregelRunStatus.Completed, source.Error?.Message);
        var instance = source.Checkpoint.Mutations.Single().Instances.Single();
        (await Engine().GetStateAsync(instance.ChildRunId))!.Status.Should().Be(PregelRunStatus.Completed);

        var internalNode = Pregel.NodeId(flow.Finish);
        var request = new PregelReexecutionRequest(PregelReexecutionMode.FromNode, [instance.NodeId, internalNode]);
        var derived = new PregelRunId("derived-local-target");
        var restoredEngine = Engine();
        var restoredOptions = options with { MutationRunner = new LocalMutationRunner(restoredEngine, graph.Compiled) };
        await restoredEngine.PreviewReexecutionAsync(graph.Compiled, source.RunId, request, restoredOptions);
        var fork = await restoredEngine.CreateReexecutionAsync(graph.Compiled, source.RunId, derived, request, restoredOptions);
        var derivedChildId = fork.Mutations.Single().Instances.Single().ChildRunId;
        derivedChildId.Should().NotBe(instance.ChildRunId);
        var derivedChild = await restoredEngine.GetStateAsync(derivedChildId);
        derivedChild!.Reexecution!.NodePath.Should().Equal(internalNode);

        var completed = await restoredEngine.ResumeAsync(graph.Compiled, derived, restoredOptions);
        completed.Status.Should().Be(PregelRunStatus.Completed, completed.Error?.Message);
        graph.Read(completed).Should().Be(1);
        flow.Prepared[1].Should().Be(1);
        flow.Finished[1].Should().Be(2);

        var expandedAgain = new PregelRunId("derived-local-expansion");
        await restoredEngine.CreateReexecutionAsync(graph.Compiled, source.RunId, expandedAgain,
            new(PregelReexecutionMode.FromNode, [graph.Compiled.Definition.EntryNode]), restoredOptions);
        var expanded = await restoredEngine.ResumeAsync(graph.Compiled, expandedAgain, restoredOptions);
        expanded.Status.Should().Be(PregelRunStatus.Completed, expanded.Error?.Message);
        var expandedChild = await restoredEngine.GetStateAsync(expanded.Checkpoint.Mutations.Single().Instances.Single().ChildRunId);
        expandedChild!.Reexecution!.WorkspaceRunId.Should().Be(source.RunId);
    }

    private sealed class LocalMutationRunner(PregelEngine engine, CompiledPregelGraph root) : IPregelMutationRunner
    {
        public ValueTask<PregelMutationExecutionResult> ExecuteAsync(PregelMutationExecutionRequest request,
            IPregelRunObserver observer, CancellationToken cancellationToken, CancellationToken finalizationCancellationToken) =>
            engine.RunMutationAsync(root, request, new(Observer: observer, FinalizationCancellationToken: finalizationCancellationToken)
            {
                MutationRunner = this
            }, cancellationToken);
    }

    [Fact]
    public async Task RemoteMutationContinue_ReusesCommittedChildResult_AndRedispatchesOnlyUnfinished()
    {
        var child = Pregel.Define<int>("remote-child").Then(MutationFlow.Input).Compile();
        var graph = Pregel.Define<int>("remote-parent").Then(MutationFlow.Input)
            .Map("items", MutationFlow.Select, value => value.ToString(), child, target: _ => "remote-machine")
            .Compile();
        var executor = new FakeRemote(graph.Compiled) { FailItem = 2 };
        var options = new PregelRunOptions { Engine = Engine(), MutationRunner = executor };
        var source = await graph.Prepare(0, options).RunAsync();
        source.Status.Should().Be(PregelRunStatus.Failed);

        var derived = new PregelRunId("derived-remote");
        await Engine().CreateReexecutionAsync(graph.Compiled, source.RunId, derived, new(PregelReexecutionMode.Continue, []), options);
        executor.FailItem = null;
        var completed = await Engine().ResumeAsync(graph.Compiled, derived, options);

        completed.Status.Should().Be(PregelRunStatus.Completed, completed.Error?.Message);
        graph.Read(completed).Items.Should().Equal(1, 2);
        executor.Calls.Should().Equal(new[] { 1, 2, 2 }, "the completed remote child is reused; only the unfinished one runs again");
        executor.ChildRunIds.Distinct().Should().HaveCount(3, "a redispatched remote child gets a new identity");
    }

    [Fact]
    public async Task RemoteMutationFromInternalNode_IsRejectedByPreviewAndCreate()
    {
        var child = Pregel.Define<int>("remote-child").Then(MutationFlow.Input).Compile();
        var graph = Pregel.Define<int>("remote-internal-node")
            .Graph("child", child, target: _ => "remote-machine")
            .Compile();
        var engine = Engine();
        var runner = new FakeRemote(graph.Compiled);
        var options = new PregelRunOptions { Engine = engine, MutationRunner = runner };
        var source = await graph.Prepare(1, options).RunAsync();
        source.Status.Should().Be(PregelRunStatus.Completed);
        var instance = source.Checkpoint.Mutations.Single().Instances.Single();
        (await engine.GetStateAsync(instance.ChildRunId)).Should().BeNull();
        var request = new PregelReexecutionRequest(PregelReexecutionMode.FromNode,
            [instance.NodeId, child.Compiled.Definition.EntryNode]);
        var derived = new PregelRunId("remote-internal-node-derived");

        var preview = () => engine.PreviewReexecutionAsync(graph.Compiled, source.RunId, request, options).AsTask();
        (await preview.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("reexecution_subgraph_unsupported");
        var create = () => engine.CreateReexecutionAsync(graph.Compiled, source.RunId, derived, request, options).AsTask();
        (await create.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("reexecution_subgraph_unsupported");
        (await engine.GetStateAsync(derived)).Should().BeNull();

        var fork = await engine.CreateReexecutionAsync(graph.Compiled, source.RunId, derived,
            new(PregelReexecutionMode.FromNode, [instance.NodeId]), options);
        var childRunId = fork.Mutations.Single().Instances.Single().ChildRunId;
        childRunId.Should().NotBe(instance.ChildRunId);
        var completed = await engine.ResumeAsync(graph.Compiled, derived, options);
        completed.Status.Should().Be(PregelRunStatus.Completed, completed.Error?.Message);
        runner.ChildRunIds.Should().Equal(instance.ChildRunId.Value, childRunId.Value);
    }

    private sealed class FakeRemote(CompiledPregelGraph root) : IPregelMutationRunner
    {
        public int? FailItem;
        public readonly List<int> Calls = [];
        public readonly List<string> ChildRunIds = [];
        public ValueTask<PregelMutationExecutionResult> ExecuteAsync(PregelMutationExecutionRequest request,
            IPregelRunObserver observer, CancellationToken cancellationToken, CancellationToken finalizationCancellationToken)
        {
            var item = System.Text.Json.JsonSerializer.Deserialize<int>(request.Input.Data);
            Calls.Add(item);
            ChildRunIds.Add(request.ChildRunId);
            return ValueTask.FromResult(item == FailItem
                ? new PregelMutationExecutionResult(request.ChildRunId, PregelRunStatus.Failed, Error: new("remote_failed", "remote child failed"))
                : new PregelMutationExecutionResult(request.ChildRunId, PregelRunStatus.Completed,
                    request.Input with { CodecId = PregelMutations.Resolve(root, request).OutputCodecId }));
        }
    }

    private sealed class MutationFlow
    {
        public bool Fail = true;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> Prepared = new();
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> Finished = new();
        public static int Input(int value, PregelNodeContext context, CancellationToken token) => value;
        public static IReadOnlyList<int> Select(int _) => [1, 2];
        public int Prepare(int value, PregelNodeContext context, CancellationToken token) { Prepared.AddOrUpdate(value, 1, (_, n) => n + 1); return value; }
        public Task<int> Finish(int value, PregelNodeContext context, CancellationToken token)
        {
            Finished.AddOrUpdate(value, 1, (_, n) => n + 1);
            if (Fail && value == 2) throw new IOException("synthetic child failure");
            return Task.FromResult(value);
        }
    }

    [Fact]
    public async Task PullInputArgumentSurvivesCheckpointRecovery()
    {
        var step = new BoundStep();
        var builder = new PregelGraphBuilder("durable-argument");
        var start = builder.Node("start", (_, _) => ValueTask.CompletedTask);
        var read = builder.Node("read", "saved argument", (arg, _, token) => new ValueTask(step.Read(arg, token)));
        var graph = builder.SetEntry(start).AddEdge(start, read).Compile();
        var source = await Engine().StartAsync(graph);
        source.Status.Should().Be(PregelRunStatus.Failed);
        var derived = new PregelRunId("derived-argument");
        await Engine().CreateReexecutionAsync(graph, source.RunId, derived, new(PregelReexecutionMode.Continue, []));

        step.Fail = false;
        (await Engine().ResumeAsync(graph, derived)).Status.Should().Be(PregelRunStatus.Completed);
        step.Value.Should().Be("saved argument");
    }

    private sealed class BoundStep
    {
        public bool Fail { get; set; } = true;
        public string? Value { get; private set; }

        public Task Read(string argument, CancellationToken token)
        {
            if (Fail) throw new IOException("synthetic failure");
            Value = argument;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Map_PreservesSummaryAfterSameTypeSkipAndCheckpointRecovery()
    {
        var steps = new SummarySteps();
        var graph = Pregel.Define<int[]>("durable-summary")
            .Stage<int>("summarize", "Summarize", stage => stage
                .Map("items", items => items, item => item.ToString(), item => item.Then(steps.Copy))
                .Then(steps.Sum)
                .Then(steps.Reset).When(_ => false)
                .Then(steps.Finish))
            .Compile();

        var source = await graph.Prepare([3, 5], new() { Engine = Engine() }).RunAsync();
        source.Status.Should().Be(PregelRunStatus.Failed);
        var derived = new PregelRunId("derived-summary");
        await Engine().CreateReexecutionAsync(graph.Compiled, source.RunId, derived, new(PregelReexecutionMode.Continue, []));

        steps.Fail = false;
        var completed = await Engine().ResumeAsync(graph.Compiled, derived);

        completed.Status.Should().Be(PregelRunStatus.Completed);
        graph.Read(completed).Should().Be(8);
        steps.SummaryCalls.Should().Be(1);
    }

    private sealed class SummarySteps
    {
        public bool Fail = true;
        public int SummaryCalls;

        public Task<int> Copy(int item, PregelNodeContext context, CancellationToken token) => Task.FromResult(item);

        public Task<int> Sum(PregelMapResult<int[], int> expansion, PregelNodeContext context, CancellationToken token)
        {
            SummaryCalls++;
            return Task.FromResult(expansion.Items.Sum());
        }

        public Task<int> Reset(int value, PregelNodeContext context, CancellationToken token) => Task.FromResult(0);

        public Task Finish(int value, PregelNodeContext context, CancellationToken token)
        {
            if (Fail) throw new IOException("synthetic failure");
            value.Should().Be(8);
            return Task.CompletedTask;
        }
    }
}
