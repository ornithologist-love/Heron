namespace Heron.Pregel.Tests;

[Anchor("Docs/pregel-engine.md#核心设计规则")]
public sealed class CheckpointStoreCasTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitBarrier_RejectsStaleBaselineAndKeepsOnlyTheWinner(bool useFileStore)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"pregel-cas-{Guid.NewGuid():N}");
        try
        {
            IPregelCheckpointStore store = useFileStore
                ? new FilePregelCheckpointStore(directory)
                : new InMemoryPregelCheckpointStore();
            var otherWriter = useFileStore ? new FilePregelCheckpointStore(directory) : store;
            var runId = new PregelRunId("cas-run");
            var baseline = new PregelCheckpoint(runId, new("baseline"), null, "mock-fingerprint", 0,
                PregelRunStatus.Running, new Dictionary<ChannelId, PregelEncodedValue>(),
                new Dictionary<ChannelId, long>(), new Dictionary<NodeId, IReadOnlyDictionary<ChannelId, long>>(), [], [], []);
            await store.CreateRunAsync(baseline);
            var winner = baseline with { CheckpointId = new("winner"), ParentCheckpointId = baseline.CheckpointId, Superstep = 1 };
            var stale = winner with { CheckpointId = new("stale") };
            var invocation = new PregelInvocation(new("mock-invocation"), new("mock-attempt"), 1, new("mock-node"),
                PregelInvocationKind.Pull, ["mock-node"], [], new(CheckpointCodecs.Unit.CodecId, CheckpointCodecs.Unit.Encode(PregelUnit.Value)));
            var pending = new PregelPendingOutcome(baseline.CheckpointId, invocation, new PregelInvocationOutcome.Succeeded([], []));

            await store.CommitBarrierAsync(runId, new(baseline.CheckpointId, winner, []));
            await otherWriter.PutOutcomeAsync(runId, pending);
            var commitStale = () => otherWriter.CommitBarrierAsync(runId,
                new(baseline.CheckpointId, stale, [invocation.LogicalInvocationId])).AsTask();

            (await commitStale.Should().ThrowAsync<PregelException>()).Which.Code.Should().Be("checkpoint_conflict");
            (await otherWriter.LoadLatestAsync(runId)).Should().BeEquivalentTo(winner);
            var history = await otherWriter.LoadHistoryAsync(runId);
            history.Select(checkpoint => checkpoint.CheckpointId).Should().Equal(baseline.CheckpointId, winner.CheckpointId);
            (await otherWriter.LoadOutcomesAsync(runId, baseline.CheckpointId)).Should().ContainSingle()
                .Which.Should().BeEquivalentTo(pending);
        }
        finally
        {
            if (useFileStore && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
