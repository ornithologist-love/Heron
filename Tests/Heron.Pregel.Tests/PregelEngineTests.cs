namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md")]
public sealed class PregelEngineTests
{

    [Fact]
    public async Task ToolExecution_NonZeroExitCodeFailsNode_AndStopsFollowingTask()
    {
        var runner = new RecordingToolExecutionRunner { ExitCode = 17 };
        var tasks = new UserP4Tasks(runner);
        var graph = Pregel
            .Define<string>("p4-tool-failure")
            .Then(tasks.MyP4Revert)
            .Then(tasks.MyP4SyncLatest)
            .Compile();

        var result = await graph.RunAsync("MyPath");

        result.Status.Should().Be(PregelRunStatus.Failed);
        result.Error!.Code.Should().Be("tool_execution_failed");
        runner.Executions.Should().ContainSingle()
            .Which.Should().BeOfType<BashExecution>();
    }

    [Fact]
    [Anchor("Docs/pregel-engine.md#核心设计规则")]
    public async Task Barrier_PublishesOrderedParallelWritesOnlyInTheNextSuperstep()
    {
        var builder = new PregelGraphBuilder("ordered-reduction");
        var sequence = builder.AggregateChannel("sequence", "", "append", static (state, update) => state + update);
        var last = builder.Node("a-writer", (context, _) =>
        {
            context.Write(sequence, "A");
            return ValueTask.CompletedTask;
        });
        var first = builder.Node("z-writer", (context, _) =>
        {
            context.Write(sequence, "Z2");
            context.Write(sequence, "Z1");
            context.Read(sequence).Should().BeEmpty();
            return ValueTask.CompletedTask;
        });
        var entry = builder.Node("entry", (context, _) =>
        {
            // The send order gives these invocations a different order from their node IDs.
            context.Send(first, PregelUnit.Value);
            context.Send(last, PregelUnit.Value);
            return ValueTask.CompletedTask;
        });
        string? observed = null;
        var reader = builder.Node("reader", (context, _) =>
        {
            observed = context.Read(sequence);
            return ValueTask.CompletedTask;
        });
        var graph = builder.SetEntry(entry).AddEdge(entry, last).AddEdge(entry, first)
            .AddEdge(last, reader).Compile();
        var store = new ReverseOutcomeStore();

        var result = await new PregelEngine(store).StartAsync(graph);

        result.Status.Should().Be(PregelRunStatus.Completed, result.Error?.Message);
        observed.Should().Be("Z2Z1A");
        CheckpointCodecs.String.Decode(result.Checkpoint.ChannelValues[sequence.Id].Data).Should().Be("Z2Z1A");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Anchor("Docs/pregel-engine.md#核心设计规则")]
    public async Task BarrierOnlyAdvancesTheVersionAndSchedulesReadersForNewOrChangedValues(bool ephemeral, bool sameInitial)
    {
        int[] initialValue = sameInitial ? [3, 7] : [];
        var builder = new PregelGraphBuilder("initial-value-write");
        var channel = ephemeral
            ? builder.EphemeralValueChannel("value", initialValue)
            : builder.LastValueChannel("value", initialValue);
        ValueTask Write(PregelNodeContext context, CancellationToken _)
        {
            context.Write(channel, [3, 7]);
            return ValueTask.CompletedTask;
        }

        var writer = builder.Node("write-initial", Write);
        var repeat = ephemeral ? null : builder.Node("repeat", Write);
        if (repeat != null) builder.AddEdge(writer, repeat);
        var reader = builder.Node("observe", (context, _) =>
        {
            context.Read(channel).Should().Equal(3, 7);
            return ValueTask.CompletedTask;
        });
        var graph = builder.SetEntry(writer).TriggerOn(reader, channel).Compile();
        var store = new InMemoryPregelCheckpointStore();

        var result = await new PregelEngine(store).StartAsync(graph);
        var history = await store.LoadHistoryAsync(result.RunId);
        AssertWrite(history, ephemeral || !sameInitial);

        if (ephemeral || !sameInitial) return;
        var initial = history[0];
        var sparseStore = new InMemoryPregelCheckpointStore();
        await sparseStore.CreateRunAsync(initial with
        {
            ChannelValues = initial.ChannelValues.Where(pair => pair.Key != channel.Id).ToDictionary(),
            ChannelVersions = initial.ChannelVersions.Where(pair => pair.Key != channel.Id).ToDictionary()
        });

        var resumed = await new PregelEngine(sparseStore).ResumeAsync(graph, initial.RunId);
        resumed.Status.Should().Be(PregelRunStatus.Completed, resumed.Error?.Message);
        AssertWrite(await sparseStore.LoadHistoryAsync(initial.RunId), changed: true);

        void AssertWrite(IReadOnlyList<PregelCheckpoint> checkpoints, bool changed)
        {
            checkpoints[^1].Status.Should().Be(PregelRunStatus.Completed);
            var write = checkpoints.First(checkpoint =>
                checkpoint.CommittedOutcomes.Any(outcome => outcome.Invocation.NodeId == writer.Id));
            write.ChannelValues.Should().ContainKey(channel.Id);
            write.ChannelVersions[channel.Id].Should().Be(checkpoints[0].ChannelVersions.GetValueOrDefault(channel.Id) + (changed ? 1 : 0));
            write.UpdatedChannels.Contains(channel.Id).Should().Be(changed);
            checkpoints.SelectMany(checkpoint => checkpoint.CommittedOutcomes)
                .DistinctBy(outcome => outcome.Invocation.LogicalInvocationId)
                .Count(outcome => outcome.Invocation.NodeId == reader.Id).Should().Be(changed ? 1 : 0);
            if (repeat == null) return;
            var repeated = checkpoints.First(checkpoint =>
                checkpoint.CommittedOutcomes.Any(outcome => outcome.Invocation.NodeId == repeat.Id));
            repeated.ChannelVersions[channel.Id].Should().Be(write.ChannelVersions[channel.Id]);
            repeated.UpdatedChannels.Should().NotContain(channel.Id);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedWritesNeverCommitAndOnlyRetryableFailuresGetANewAttempt(bool retryable)
    {
        var calls = new List<(PregelInvocationId Invocation, PregelAttemptId Attempt, int Number)>();
        var builder = new PregelGraphBuilder("retry");
        var value = builder.LastValueChannel("value", 7);
        var node = builder.Node(
            "flaky",
            (context, _) =>
            {
                calls.Add((context.InvocationId, context.AttemptId, context.AttemptNumber));
                if (context.AttemptNumber == 1)
                {
                    context.Write(value, 99);
                    if (!retryable) throw new InvalidOperationException("boom");
                    throw new PregelException("transient", "try again");
                }

                return ValueTask.CompletedTask;
            },
            new PregelRetryPolicy(MaxAttempts: 2, RetryableErrorCodes: new HashSet<string> { "transient" }));
        var graph = builder.SetEntry(node).Compile();

        var result = await new PregelEngine().StartAsync(graph);

        CheckpointCodecs.Int32.Decode(result.Checkpoint.ChannelValues[value.Id].Data).Should().Be(7);
        if (!retryable)
        {
            result.Status.Should().Be(PregelRunStatus.Failed);
            result.Error!.Code.Should().Be("node_exception");
            calls.Should().ContainSingle();
            return;
        }
        result.Status.Should().Be(PregelRunStatus.Completed);
        calls.Select(call => call.Number).Should().Equal(1, 2);
        calls[0].Invocation.Should().Be(calls[1].Invocation);
        calls[0].Attempt.Should().NotBe(calls[1].Attempt);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("interrupt")]
    [InlineData("value")]
    [Anchor("Docs/pregel-engine.md#核心设计规则")]
    public async Task Resume_RejectsTopologyDriftAndPreservesThePendingInterrupt(string entryPoint)
    {
        const string graphId = "topology-drift";
        var original = new PregelGraphBuilder(graphId);
        var graph = original.SetEntry(original.Node("approval", Pause)).Compile();
        var edited = new PregelGraphBuilder(graphId);
        var gate = edited.Node("approval", Pause);
        var successor = edited.Node("new-successor", static (_, _) => ValueTask.CompletedTask);
        var revisedGraph = edited.SetEntry(gate).AddEdge(gate, successor).Compile();
        var store = new InMemoryPregelCheckpointStore();
        var engine = new PregelEngine(store);

        var paused = await engine.StartAsync(graph);

        paused.Status.Should().Be(PregelRunStatus.Interrupted);
        var interrupt = paused.Interrupt!;
        var pending = await store.LoadOutcomesAsync(paused.RunId, interrupt.BaseCheckpointId);
        pending.Should().ContainSingle(outcome => outcome.Outcome is PregelInvocationOutcome.Interrupted);
        var resume = () => entryPoint switch
        {
            "run" => engine.ResumeAsync(revisedGraph, paused.RunId).AsTask(),
            "interrupt" => engine.ResumeAsync(revisedGraph, paused.RunId, interrupt.InterruptId).AsTask(),
            "value" => engine.ResumeWithValueAsync(revisedGraph, paused.RunId, interrupt.InterruptId, "approved").AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(entryPoint))
        };

        (await resume.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("graph_fingerprint_mismatch");
        (await store.LoadLatestAsync(paused.RunId)).Should().BeEquivalentTo(paused.Checkpoint);
        (await store.LoadOutcomesAsync(paused.RunId, interrupt.BaseCheckpointId)).Should().BeEquivalentTo(pending);

        static ValueTask Pause(PregelNodeContext context, CancellationToken _)
        {
            context.Interrupt("pending approval", 7);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReverseOutcomeStore : IPregelCheckpointStore
    {
        private readonly InMemoryPregelCheckpointStore _inner = new();

        public ValueTask CreateRunAsync(PregelCheckpoint initial, CancellationToken token) => _inner.CreateRunAsync(initial, token);
        public ValueTask<PregelCheckpoint?> LoadLatestAsync(PregelRunId runId, CancellationToken token) => _inner.LoadLatestAsync(runId, token);
        public ValueTask PutOutcomeAsync(PregelRunId runId, PregelPendingOutcome outcome, CancellationToken token) =>
            _inner.PutOutcomeAsync(runId, outcome, token);
        public ValueTask CommitBarrierAsync(PregelRunId runId, PregelBarrierCommit commit, CancellationToken token) =>
            _inner.CommitBarrierAsync(runId, commit, token);

        public async ValueTask<IReadOnlyList<PregelPendingOutcome>> LoadOutcomesAsync(
            PregelRunId runId, PregelCheckpointId baseId, CancellationToken token)
        {
            var outcomes = await _inner.LoadOutcomesAsync(runId, baseId, token);
            return outcomes.OrderByDescending(outcome => string.Join('/', outcome.Invocation.Path), StringComparer.Ordinal)
                .Select(outcome => outcome.Outcome is PregelInvocationOutcome.Succeeded succeeded
                    ? outcome with { Outcome = succeeded with { Writes = succeeded.Writes.Reverse().ToArray() } }
                    : outcome)
                .ToArray();
        }
    }

    private sealed class RecordingToolExecutionRunner : IToolExecutionRunner
    {
        public List<ToolExecution> Executions { get; } = [];
        public int ExitCode { get; init; }

        public ValueTask<ToolExecutionResult> ExecuteAsync(
            ToolExecution execution,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Executions.Add(execution);
            return ValueTask.FromResult(new ToolExecutionResult(ExitCode, "", ""));
        }
    }

    private sealed class UserP4Tasks(IToolExecutionRunner runner)
    {
        public Task MyP4Revert(string _, PregelNodeContext context, CancellationToken token) =>
            RunCheckedAsync(NewBashExecution("p4 -c heron-workspace revert //..."), context, token);

        public Task MyP4SyncLatest(string path, PregelNodeContext context, CancellationToken token) =>
            RunCheckedAsync(NewPSExecution($"p4 -c heron-workspace sync //{path}/...#head"), context, token);

        private async Task RunCheckedAsync(ToolExecution execution, PregelNodeContext context, CancellationToken token)
        {
            var result = await runner.ExecuteAsync(execution, context.Output, token).ConfigureAwait(false);
            if (!result.Succeeded)
                throw new PregelException("tool_execution_failed", $"{execution.GetType().Name} exited with code {result.ExitCode}.");
        }
    }
}
