namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md#手动继续与从节点重新运行")]
public sealed class ReexecutionTests
{
    private sealed class Chain
    {
        public readonly Dictionary<string, int> Executions = new(StringComparer.Ordinal);
        public bool FailMiddle = true;
        public CompiledPregelGraph Graph { get; }

        public Chain()
        {
            var builder = new PregelGraphBuilder("reexecution-chain");
            var first = builder.Node("first", (_, _) => Count("first"));
            var middle = builder.Node("middle", (_, _) =>
            {
                Count("middle");
                return FailMiddle ? throw new InvalidOperationException("middle failed") : ValueTask.CompletedTask;
            });
            var last = builder.Node("last", (_, _) => Count("last"));
            Graph = builder.SetEntry(first).AddEdge(first, middle).AddEdge(middle, last).Compile();
        }

        private ValueTask Count(string node)
        {
            Executions[node] = Executions.GetValueOrDefault(node) + 1;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Events(Action<PregelRunEvent>? onEvent = null) : IPregelRunObserver
    {
        public readonly List<PregelRunEvent> Items = [];
        public void OnEvent(PregelRunEvent value)
        {
            lock (Items) Items.Add(value);
            onEvent?.Invoke(value);
        }
        public string GetRunDirectory(PregelRunId runId) => Path.Combine(Path.GetTempPath(), "heron-reexecution", runId.Value);
    }

    [Fact]
    public async Task Continue_LeavesSourceUntouched_AndDoesNotRepeatCommittedNodes()
    {
        var chain = new Chain();
        var engine = new PregelEngine();
        var failed = await engine.StartAsync(chain.Graph);
        failed.Status.Should().Be(PregelRunStatus.Failed);
        var sourceBefore = await engine.GetStateAsync(failed.RunId);

        chain.FailMiddle = false;
        var derived = new PregelRunId("derived");
        await engine.CreateReexecutionAsync(chain.Graph, failed.RunId, derived, new(PregelReexecutionMode.Continue, []));
        var result = await engine.ResumeAsync(chain.Graph, derived);

        result.Status.Should().Be(PregelRunStatus.Completed);
        chain.Executions["first"].Should().Be(1, "a node committed before the restored barrier is inherited, not executed");
        chain.Executions["last"].Should().Be(1);
        var sourceAfter = await engine.GetStateAsync(failed.RunId);
        sourceAfter!.CheckpointId.Should().Be(sourceBefore!.CheckpointId, "the source run keeps its terminal state");
        sourceAfter.Status.Should().Be(PregelRunStatus.Failed);
    }

    [Fact]
    public async Task FromNode_ExecutesSelectedNodeAndLaterBarriers_Only()
    {
        var chain = new Chain { FailMiddle = false };
        var engine = new PregelEngine();
        var completed = await engine.StartAsync(chain.Graph);
        completed.Status.Should().Be(PregelRunStatus.Completed);
        chain.Executions.Clear();

        var derived = new PregelRunId("from-middle");
        await engine.CreateReexecutionAsync(chain.Graph, completed.RunId, derived,
            new(PregelReexecutionMode.FromNode, [new NodeId("middle")]));
        var result = await engine.ResumeAsync(chain.Graph, derived);

        result.Status.Should().Be(PregelRunStatus.Completed);
        chain.Executions.Should().NotContainKey("first");
        chain.Executions["middle"].Should().Be(1);
        chain.Executions["last"].Should().Be(1);
    }

    [Fact]
    public async Task Preview_RejectsLikeCreate_WithoutCreatingAnyRun()
    {
        var chain = new Chain { FailMiddle = false };
        var store = new InMemoryPregelCheckpointStore();
        var engine = new PregelEngine(store);
        var completed = await engine.StartAsync(chain.Graph);

        var continueCompleted = () => engine.PreviewReexecutionAsync(chain.Graph, completed.RunId,
            new(PregelReexecutionMode.Continue, [])).AsTask();
        (await continueCompleted.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("reexecution_not_stopped");
        var create = () => engine.CreateReexecutionAsync(chain.Graph, completed.RunId, new PregelRunId("never"),
            new(PregelReexecutionMode.Continue, [])).AsTask();
        (await create.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("reexecution_not_stopped");

        var preview = await engine.PreviewReexecutionAsync(chain.Graph, completed.RunId,
            new(PregelReexecutionMode.FromNode, [new NodeId("last")]));
        preview.InheritedNodes.Select(x => x.NodeId.Value).Should().Contain(["first", "middle"]);
        (await store.LoadLatestAsync(new PregelRunId("never"))).Should().BeNull();
        (await store.LoadLatestAsync(new PregelRunId("reexecution-preview"))).Should().BeNull("a preview never persists a run");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FromNode_PreviewAndCreateRejectAnAddressThatMatchesMultipleRounds(bool preview)
    {
        var builder = new PregelGraphBuilder("reexecution-loop");
        var iteration = builder.LastValueChannel("iteration", 0);
        var loop = builder.Node("loop", (context, _) =>
        {
            if (context.Read(iteration) == 0) context.Write(iteration, 1);
            return ValueTask.CompletedTask;
        });
        var graph = builder.SetEntry(loop).TriggerOn(loop, iteration).Compile();
        var created = new List<PregelRunId>();
        var store = new ObservingCheckpointStore(new InMemoryPregelCheckpointStore(),
            afterCreate: checkpoint => created.Add(checkpoint.RunId));
        var engine = new PregelEngine(store);
        var source = await engine.StartAsync(graph);
        source.Status.Should().Be(PregelRunStatus.Completed, source.Error?.Message);
        var history = await store.LoadHistoryAsync(source.RunId);
        history.SelectMany(checkpoint => checkpoint.CommittedOutcomes)
            .Where(outcome => outcome.Invocation.NodeId == loop.Id)
            .Select(outcome => outcome.Invocation.LogicalInvocationId).Distinct().Should().HaveCount(2);
        var request = new PregelReexecutionRequest(PregelReexecutionMode.FromNode, [loop.Id]);
        var derived = new PregelRunId("ambiguous-derived");

        Func<Task> reexecute = preview
            ? () => engine.PreviewReexecutionAsync(graph, source.RunId, request).AsTask()
            : () => engine.CreateReexecutionAsync(graph, source.RunId, derived, request).AsTask();

        (await reexecute.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("reexecution_node_ambiguous");
        created.Should().Equal(source.RunId);
        (await store.LoadLatestAsync(source.RunId)).Should().BeEquivalentTo(source.Checkpoint);
    }

    private static int _prepared, _cleaned, _failures;
    private static void Prepare(PregelUnit _, PregelNodeContext context, CancellationToken token) => Interlocked.Increment(ref _prepared);
    private static Task Fail(PregelUnit _, PregelNodeContext context, CancellationToken token) =>
        Interlocked.Decrement(ref _failures) >= 0 ? throw new InvalidOperationException("boom") : Task.CompletedTask;
    private static void Cleanup(PregelOutcome<PregelUnit, PregelUnit> _, PregelNodeContext context, CancellationToken token) =>
        Interlocked.Increment(ref _cleaned);

    [Fact]
    public async Task GraphWithFinally_ContinuesFromBodyCheckpoint_WithItsOwnFinally()
    {
        var graph = Pregel.Define<PregelUnit>("reexecution-finally")
            .Then(Prepare)
            .Then(Fail)
            .Finally(stage => stage.Then(Cleanup))
            .Compile();
        _prepared = 0; _cleaned = 0; _failures = 1;
        var engine = new PregelEngine();
        var failed = await graph.Prepare(PregelUnit.Value, new() { Engine = engine }).RunAsync();
        failed.Status.Should().Be(PregelRunStatus.Failed);

        var derived = new PregelRunId("finally-continue");
        await engine.CreateReexecutionAsync(graph.Compiled, failed.RunId, derived, new(PregelReexecutionMode.Continue, []));
        var result = await engine.ResumeAsync(graph.Compiled, derived);

        result.Status.Should().Be(PregelRunStatus.Completed);
        _prepared.Should().Be(1, "a node committed before the failure is inherited, not executed again");
        _cleaned.Should().Be(2, "the source and the derived run each run their own Finally");
    }

    [Fact]
    public async Task Continue_UsesTheBodyCheckpointOfAChildStoppedInFinally()
    {
        var child = Pregel.Define<PregelUnit>("stopped-child")
            .Then(Prepare)
            .Then(Fail)
            .Finally(stage => stage.Then(Cleanup))
            .Compile();
        var graph = Pregel.Define<PregelUnit>("stopped-parent").Graph("child", child).Compile();
        var parentId = new PregelRunId("stopped-parent-source");
        var childCrashed = false;
        var parentCrashed = false;
        var store = new ObservingCheckpointStore(new InMemoryPregelCheckpointStore(), commit =>
        {
            var next = commit.NextCheckpoint;
            if (!childCrashed && next.RunId != parentId && next.Finalization is not null && commit.ConsumedOutcomeIds.Count > 0)
            {
                childCrashed = true;
                throw new IOException("simulated exit in child cleanup");
            }
            if (childCrashed && !parentCrashed && next.RunId == parentId && next.Status == PregelRunStatus.Failed)
            {
                parentCrashed = true;
                throw new IOException("simulated exit before closing the parent");
            }
        });
        _prepared = 0; _cleaned = 0; _failures = 1;
        var engine = new PregelEngine(store);
        var start = () => engine.StartAsync(graph.Compiled, parentId,
            new PregelVariables().Set(graph.InputVariable, PregelUnit.Value)).AsTask();
        await start.Should().ThrowAsync<IOException>();
        var parent = (await engine.GetStateAsync(parentId))!;
        parent.Status.Should().Be(PregelRunStatus.Running);
        var childId = parent.Mutations.Single().Instances.Single().ChildRunId;
        var stoppedChild = (await engine.GetStateAsync(childId))!;
        stoppedChild.Status.Should().Be(PregelRunStatus.Running);
        stoppedChild.Finalization.Should().NotBeNull();
        (await engine.CloseStoppedRunAsync(parentId, new("run_stopped", "mock host exit")))!.Status
            .Should().Be(PregelRunStatus.Failed);

        var derived = new PregelRunId("stopped-parent-continue");
        await engine.CreateReexecutionAsync(graph.Compiled, parentId, derived, new(PregelReexecutionMode.Continue, []));
        (await engine.ResumeAsync(graph.Compiled, derived)).Status.Should().Be(PregelRunStatus.Completed);
        _prepared.Should().Be(1, "the child's committed body work is inherited");
        _cleaned.Should().Be(1, "only the derived child completes its cleanup");
        (await engine.GetStateAsync(childId))!.CheckpointId.Should().Be(stoppedChild.CheckpointId);
    }

    private static Task FailCleanup(PregelOutcome<PregelUnit, PregelUnit> _, PregelNodeContext context, CancellationToken token) =>
        throw new InvalidOperationException("cleanup boom");

    private sealed class CleanupRecorder<TInput, TOutput>
    {
        public int Calls { get; private set; }
        public void Record(PregelOutcome<TInput, TOutput> _, PregelNodeContext context, CancellationToken token) => Calls++;
    }

    private sealed class StopNode<T>(CancellationTokenSource stop)
    {
        public void Cancel(T _, PregelNodeContext context, CancellationToken token)
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
        }
    }

    private const string MutationFailure = "synthetic mutation failure";
    private static Task<int> FailChild(int _, PregelNodeContext context, CancellationToken token) =>
        throw new IOException(MutationFailure);

    [Fact]
    public async Task FailedFinally_EndsAsFailure_CarryingBodyAndCleanupErrors()
    {
        var graph = Pregel.Define<PregelUnit>("reexecution-finally-fails")
            .Then(Prepare)
            .Then(Fail)
            .Finally(stage => stage.Then(FailCleanup))
            .Compile();
        _failures = 1;
        var engine = new PregelEngine();
        var result = await graph.Prepare(PregelUnit.Value, new() { Engine = engine }).RunAsync();

        result.Status.Should().Be(PregelRunStatus.Failed, "unfinished cleanup is a failure, never a pending decision");
        result.Error!.Message.Should().Contain("boom").And.Contain("cleanup boom");
        (await engine.GetStateAsync(result.RunId))!.Finalization.Should().BeNull();
        await engine.PreviewReexecutionAsync(graph.Compiled, result.RunId, new(PregelReexecutionMode.Continue, []));
    }

    [Fact]
    public async Task CancelledMutationBarrier_RunsFinallyAndPreservesTheDurableInstanceFailure()
    {
        using var stopBody = new CancellationTokenSource();
        var store = new InMemoryPregelCheckpointStore();
        var runId = new PregelRunId(Guid.NewGuid().ToString("N"));
        var child = Pregel.Define<int>("failing-child")
            .Then(FailChild)
            .Compile();
        var recorder = new CleanupRecorder<int[], PregelMapResult<int[], int>>();
        var graph = Pregel.Define<int[]>("cancelled-mutation-barrier")
            .Map("items", items => items, item => item.ToString(), child, PregelMutationMode.Parallel)
            .Finally(cleanup => cleanup.Then(recorder.Record))
            .Compile();
        // Stop after the first instance reports failure so the other invocation never gets a slot.
        var events = new Events(value =>
        {
            if (value.RunId == runId && value.Kind == "node.finished" && value.Error?.Message == MutationFailure)
                stopBody.Cancel();
        });
        var engine = new PregelEngine(store);
        var result = await engine.StartAsync(graph.Compiled, runId, new PregelVariables().Set(graph.InputVariable, [1, 2]),
            new(MaxDegreeOfParallelism: 1, Observer: events), stopBody.Token);

        stopBody.IsCancellationRequested.Should().BeTrue();
        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Checkpoint.BodyResult!.Error!.Message.Should().Be(MutationFailure);
        result.Error!.Message.Should().Be(MutationFailure);
        recorder.Calls.Should().Be(1);
        var instances = result.Checkpoint.Mutations.Single().Instances.Select(instance => instance.NodeId);
        events.Items.Where(item => item.Kind == "node.started" && item.NodeId is { } node && instances.Contains(node))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task CancelledBodyAndStoppedFinally_WithAContinuedCleanupError_EndAsFailed()
    {
        using var stopBody = new CancellationTokenSource();
        using var stopCleanup = new CancellationTokenSource();
        var body = new StopNode<PregelUnit>(stopBody);
        var final = new StopNode<PregelOutcome<PregelUnit, PregelUnit>>(stopCleanup);
        var graph = Pregel.Define<PregelUnit>("cancelled-body-stopped-cleanup")
            .Then(body.Cancel)
            .Finally(cleanup => cleanup.Then(FailCleanup).ContinueOnError().Then(final.Cancel))
            .Compile();

        var options = new PregelRunOptions(FinalizationCancellationToken: stopCleanup.Token);
        var result = await graph.Prepare(PregelUnit.Value, options).RunAsync(stopBody.Token);

        result.Checkpoint.BodyResult!.Status.Should().Be(PregelRunStatus.Cancelled);
        stopCleanup.IsCancellationRequested.Should().BeTrue();
        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Error!.Message.Should().Contain("cleanup boom");
        result.Error.Details.Should().ContainKey("finalization.stop");
    }

    private sealed class BlockedCleanup
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Wait(PregelOutcome<PregelUnit, PregelUnit> _, PregelNodeContext context, CancellationToken token)
        {
            Started.TrySetResult();
            return Release.Task;
        }
    }

    [Fact]
    public async Task StoppedParallelFinally_PreservesFailureWhileAnotherNodeIsStillRunning()
    {
        using var stopBody = new CancellationTokenSource();
        using var stopCleanup = new CancellationTokenSource();
        var body = new StopNode<PregelUnit>(stopBody);
        var blocked = new BlockedCleanup();
        var durableFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ObservingCheckpointStore(new InMemoryPregelCheckpointStore(), afterOutcome: outcome =>
        {
            if (outcome.Outcome is PregelInvocationOutcome.Failed { Error.Message: "cleanup boom" })
                durableFailure.TrySetResult();
        });
        var graph = Pregel.Define<PregelUnit>("stopped-parallel-finally")
            .Then(body.Cancel)
            .Finally(stage => stage.Parallel(branch => branch.Then(FailCleanup), branch => branch.Then(blocked.Wait)))
            .Compile();
        var options = new PregelRunOptions(FinalizationCancellationToken: stopCleanup.Token) { Engine = new(store) };
        var execution = graph.Prepare(PregelUnit.Value, options).RunAsync(stopBody.Token);
        try
        {
            await Task.WhenAll(durableFailure.Task, blocked.Started.Task).WaitAsync(TimeSpan.FromSeconds(10));
            stopCleanup.Cancel();

            var result = await execution.WaitAsync(TimeSpan.FromSeconds(10));
            result.Checkpoint.BodyResult!.Status.Should().Be(PregelRunStatus.Cancelled);
            result.Status.Should().Be(PregelRunStatus.Failed);
            result.Error!.Message.Should().Contain("cleanup boom");
            result.Error.Details!.Values.Should().Contain("cleanup boom");
        }
        finally { blocked.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData("mutex_limit_conflict")]
    [InlineData("mutex_limit_invalid")]
    public async Task ResumedFinally_PreservesResourceLimitRejection(string code)
    {
        var store = CrashOnFirstBarrier(commit => commit.NextCheckpoint.Finalization is not null);
        var engine = new PregelEngine(store);
        var cleanup = new CleanupRecorder<PregelUnit, PregelUnit>();
        var graph = Pregel.Define<PregelUnit>("finally-resource-conflict")
            .Then(Prepare)
            .Finally(stage => stage.Then(cleanup.Record))
            .Compile();
        var run = graph.Prepare(PregelUnit.Value, new() { Engine = engine });
        var start = () => run.RunAsync();
        await start.Should().ThrowAsync<IOException>();
        (await engine.GetStateAsync(run.Id))!.Finalization.Should().NotBeNull();

        const string message = "mock resource limit rejection";
        var result = await engine.ResumeAsync(graph.Compiled, run.Id,
            new PregelRunOptions { ResourceCoordinator = new RejectResources(code, message) });

        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Error!.Code.Should().Be(code);
        result.Error.Message.Should().Contain(message);
        result.Error.Details!["finalization.stop"].Should().Be(message);
        cleanup.Calls.Should().Be(0);
    }

    private sealed class RejectResources(string code, string message) : IPregelResourceCoordinator
    {
        public ValueTask<IPregelResourceLease> AcquireAsync(PregelResourceRequest request,
            Action<IReadOnlyList<PregelResourceWaitState>> waiting, CancellationToken cancellationToken) =>
            throw new PregelException(code, message);
    }

    private sealed class DerivedBodySteps
    {
        public int PeerCalls { get; private set; }
        public void Peer(PregelUnit _, PregelNodeContext context, CancellationToken token) => PeerCalls++;
        public static Task Fail(PregelUnit _, PregelNodeContext context, CancellationToken token) =>
            throw new IOException("synthetic body failure");
    }

    [Fact]
    public async Task Continue_FirstBarrierFails_FinallyDoesNotReplayBodySeedsOrRepeatReuseEvents()
    {
        var store = new InMemoryPregelCheckpointStore();
        var engine = new PregelEngine(store);
        var steps = new DerivedBodySteps();
        var recorder = new CleanupRecorder<PregelUnit, PregelUnit>();
        var graph = Pregel.Define<PregelUnit>("first-derived-barrier-fails")
            .Then(Prepare)
            .Parallel(branch => branch.Then(steps.Peer), branch => branch.Then(DerivedBodySteps.Fail))
            .Finally(cleanup => cleanup.Then(recorder.Record))
            .Compile();
        var source = await graph.Prepare(PregelUnit.Value, new() { Engine = engine }).RunAsync();
        source.Status.Should().Be(PregelRunStatus.Failed);
        var derived = new PregelRunId("first-derived-barrier");
        var events = new Events();
        var options = new PregelRunOptions(Observer: events);
        var fork = await engine.CreateReexecutionAsync(graph.Compiled, source.RunId, derived,
            new(PregelReexecutionMode.Continue, []), options);
        var seed = fork.ReplayOutcomes.Should().ContainSingle().Which;
        var inherited = fork.Reexecution!.InheritedNodes;
        inherited.Should().NotBeEmpty();

        var result = await engine.ResumeAsync(graph.Compiled, derived, options);

        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Error!.Message.Should().Be("synthetic body failure");
        recorder.Calls.Should().Be(2);
        steps.PeerCalls.Should().Be(1);
        events.Items.Where(item => item.Kind == "node.reused").Select(item => item.NodeId)
            .Should().BeEquivalentTo(inherited.Select(item => (NodeId?)item.NodeId).Append(seed.Invocation.NodeId));
        var finallyPending = (await store.LoadHistoryAsync(derived)).Single(item =>
            item.CheckpointId.Value.StartsWith("finally-pending-", StringComparison.Ordinal));
        finallyPending.Superstep.Should().Be(fork.Superstep);
        finallyPending.ReplayOutcomes.Should().BeEmpty();
        (await store.LoadOutcomesAsync(derived, finallyPending.CheckpointId)).Should().BeEmpty();
    }

    [Fact]
    public async Task StoppedRun_ClosesAsFailure_WithoutRunningFinally_AndCanBeContinued()
    {
        var graph = Pregel.Define<PregelUnit>("stopped-finally")
            .Then(Prepare)
            .Then(Fail)
            .Finally(stage => stage.Then(Cleanup))
            .Compile();
        _prepared = 0; _cleaned = 0; _failures = 0;
        var engine = new PregelEngine(CrashOnFirstBarrier());
        var run = graph.Prepare(PregelUnit.Value, new() { Engine = engine });
        var runId = run.Id;
        var crash = () => run.RunAsync();
        await crash.Should().ThrowAsync<Exception>("the owner stops driving the run in the middle of its body");

        var failed = await engine.CloseStoppedRunAsync(runId, new("owner_exited", "进程退出"));

        failed!.Status.Should().Be(PregelRunStatus.Failed);
        failed.Error!.Message.Should().Contain("进程退出");
        _cleaned.Should().Be(0, "the owner is gone; closing never executes graph code");
        _prepared.Should().Be(1);

        var derived = new PregelRunId("stopped-continue");
        await engine.CreateReexecutionAsync(graph.Compiled, runId, derived, new(PregelReexecutionMode.Continue, []));
        (await engine.ResumeAsync(graph.Compiled, derived)).Status.Should().Be(PregelRunStatus.Completed);
        _prepared.Should().Be(1, "the durable outcome of the stopped run is reused");
        _cleaned.Should().Be(1, "the derived run runs its own Finally");
    }

    [Fact]
    public async Task CloseStoppedRun_PublishesFailure_ThatCanBeContinued()
    {
        var chain = new Chain { FailMiddle = false };
        var engine = new PregelEngine(CrashOnFirstBarrier());
        var runId = new PregelRunId("crashed");
        var crash = () => engine.StartAsync(chain.Graph, runId).AsTask();
        await crash.Should().ThrowAsync<Exception>();

        var closed = await engine.CloseStoppedRunAsync(runId, new("owner_exited", "进程退出"));
        closed!.Status.Should().Be(PregelRunStatus.Failed);

        var derived = new PregelRunId("crashed-continue");
        await engine.CreateReexecutionAsync(chain.Graph, runId, derived, new(PregelReexecutionMode.Continue, []));
        (await engine.ResumeAsync(chain.Graph, derived)).Status.Should().Be(PregelRunStatus.Completed);
    }

    private static IPregelCheckpointStore CrashOnFirstBarrier(Func<PregelBarrierCommit, bool>? select = null)
    {
        var crashed = false;
        return new ObservingCheckpointStore(new InMemoryPregelCheckpointStore(), commit =>
        {
            // Lifecycle commits consume nothing; crash before a node outcome can be committed.
            if (crashed || commit.ConsumedOutcomeIds.Count == 0 || select?.Invoke(commit) == false) return;
            crashed = true;
            throw new IOException("simulated crash before the barrier commit");
        });
    }

    private sealed class ObservingCheckpointStore(IPregelCheckpointStore inner, Action<PregelBarrierCommit>? beforeCommit = null,
        Action<PregelPendingOutcome>? afterOutcome = null, Action<PregelCheckpoint>? afterCreate = null) : IPregelCheckpointStore
    {
        public ValueTask<IReadOnlyList<PregelCheckpoint>> LoadHistoryAsync(PregelRunId runId, CancellationToken token = default) =>
            inner.LoadHistoryAsync(runId, token);
        public async ValueTask CreateRunAsync(PregelCheckpoint initial, CancellationToken token = default)
        {
            await inner.CreateRunAsync(initial, token);
            afterCreate?.Invoke(initial);
        }
        public ValueTask<PregelCheckpoint?> LoadLatestAsync(PregelRunId runId, CancellationToken token = default) => inner.LoadLatestAsync(runId, token);
        public async ValueTask PutOutcomeAsync(PregelRunId runId, PregelPendingOutcome outcome, CancellationToken token = default)
        {
            await inner.PutOutcomeAsync(runId, outcome, token);
            afterOutcome?.Invoke(outcome);
        }
        public ValueTask<IReadOnlyList<PregelPendingOutcome>> LoadOutcomesAsync(PregelRunId runId, PregelCheckpointId baseId,
            CancellationToken token = default) => inner.LoadOutcomesAsync(runId, baseId, token);
        public ValueTask CommitBarrierAsync(PregelRunId runId, PregelBarrierCommit commit, CancellationToken token = default)
        {
            beforeCommit?.Invoke(commit);
            return inner.CommitBarrierAsync(runId, commit, token);
        }
    }

    [Fact]
    public async Task OrdinaryRecovery_DoesNotReportReuse()
    {
        var chain = new Chain { FailMiddle = false };
        var engine = new PregelEngine(CrashOnFirstBarrier());
        var runId = new PregelRunId("ordinary");
        var crash = () => engine.StartAsync(chain.Graph, runId).AsTask();
        await crash.Should().ThrowAsync<Exception>();
        (await engine.GetStateAsync(runId))!.Status.Should().Be(PregelRunStatus.Running, "the crash left a durable outcome to replay");

        var events = new Events();
        var result = await engine.ResumeAsync(chain.Graph, runId, new PregelRunOptions(Observer: events));

        result.Status.Should().Be(PregelRunStatus.Completed);
        chain.Executions["first"].Should().Be(1, "the durable outcome is replayed");
        events.Items.Should().NotContain(x => x.Kind == "node.reused",
            "only seeds copied from a source run are reuse; a run's own durable outcomes are ordinary replay");
    }
}
