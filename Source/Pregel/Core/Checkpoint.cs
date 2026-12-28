using System.Text.Json;
using System.Text.Json.Serialization;

namespace Heron.Pregel;

public enum PregelRunStatus
{
    Running,
    Completed,
    Failed,
    Interrupted,
    Cancelled,
}

public sealed record PregelSendPacket(
    NodeId TargetNodeId,
    PregelEncodedValue Payload,
    IReadOnlyList<string> ParentPath,
    int SendIndex);

public enum PregelInterruptPosition
{
    Before,
    Within,
    After,
}

public sealed record PregelInterruptMarker(
    PregelInterruptPosition Position,
    NodeId NodeId,
    PregelInvocationId InvocationId);

public sealed record PregelInterruptState(
    string InterruptId,
    PregelCheckpointId BaseCheckpointId,
    NodeId NodeId,
    PregelInvocationId InvocationId,
    PregelInterruptPosition Position,
    string Reason,
    PregelEncodedValue? Payload);

public sealed record PregelResumeState(
    string InterruptId,
    PregelInvocationId InvocationId,
    PregelEncodedValue Value);

/// <summary>A stopped body whose single Finally pass is running; the terminal status is published when it ends.</summary>
public sealed record PregelRunFinalization(
    PregelRunStatus Status,
    PregelError? Error)
{
    public IReadOnlyDictionary<NodeId, PregelError> Errors { get; init; } = new Dictionary<NodeId, PregelError>();
}

public sealed record PregelBodyResult(PregelRunStatus Status, PregelError? Error);

public sealed record PregelCheckpoint(
    PregelRunId RunId,
    PregelCheckpointId CheckpointId,
    PregelCheckpointId? ParentCheckpointId,
    string GraphFingerprint,
    long Superstep,
    PregelRunStatus Status,
    IReadOnlyDictionary<ChannelId, PregelEncodedValue> ChannelValues,
    IReadOnlyDictionary<ChannelId, long> ChannelVersions,
    IReadOnlyDictionary<NodeId, IReadOnlyDictionary<ChannelId, long>> VersionsSeen,
    IReadOnlyList<ChannelId> UpdatedChannels,
    IReadOnlyList<PregelSendPacket> PendingSends,
    IReadOnlyList<PregelInterruptMarker> InterruptMarkers,
    PregelInterruptState? Interrupt = null,
    PregelResumeState? Resume = null) : IJsonOnDeserializing
{
    private bool _executionStarted;

    public IReadOnlyList<string> MutexKeys { get; init; } = [];
    public IReadOnlyDictionary<string, int> MutexLimits { get; init; } = new Dictionary<string, int>();
    public string WorkingDirectory { get; init; } = "";
    /// <summary>False until the run first holds its resources.</summary>
    [JsonConverter(typeof(NullAsStartedConverter))]
    public bool ExecutionStarted { get => _executionStarted; init => _executionStarted = value; }

    // Legacy checkpoints without this field may already have executed.
    void IJsonOnDeserializing.OnDeserializing() => _executionStarted = true;

    public PregelError? Error { get; init; }
    public PregelRunFinalization? Finalization { get; init; }
    public PregelBodyResult? BodyResult { get; init; }
    /// <summary>Latest body failure per node that was committed with ContinueOnError; retained after barriers and resume.</summary>
    public IReadOnlyDictionary<NodeId, PregelError> ContinuedErrors { get; init; } = new Dictionary<NodeId, PregelError>();
    public long RunGraphRevision { get; init; }
    public IReadOnlyList<PregelMutationPlan> Mutations { get; init; } = [];
    /// <summary>Outcomes consumed by the barrier producing this checkpoint; retained for explicit reexecution.</summary>
    public IReadOnlyList<PregelPendingOutcome> CommittedOutcomes { get; init; } = [];
    public PregelReexecutionOrigin? Reexecution { get; init; }
    /// <summary>Seeds of the first derived barrier. Durable together with the initial checkpoint.</summary>
    public IReadOnlyList<PregelPendingOutcome> ReplayOutcomes { get; init; } = [];
}

public sealed record PregelBarrierCommit(
    PregelCheckpointId BaseCheckpointId,
    PregelCheckpoint NextCheckpoint,
    IReadOnlyList<PregelInvocationId> ConsumedOutcomeIds);

public interface IPregelCheckpointStore
{
    /// <summary>Committed parent chain, oldest first. Uncommitted checkpoint files must never be included.</summary>
    ValueTask<IReadOnlyList<PregelCheckpoint>> LoadHistoryAsync(PregelRunId runId, CancellationToken cancellationToken = default) =>
        throw new PregelException("reexecution_store_unsupported", "此检查点存储不支持派生运行。");
    ValueTask CreateRunAsync(PregelCheckpoint initialCheckpoint, CancellationToken cancellationToken = default);
    ValueTask<PregelCheckpoint?> LoadLatestAsync(PregelRunId runId, CancellationToken cancellationToken = default);
    ValueTask PutOutcomeAsync(PregelRunId runId, PregelPendingOutcome outcome, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<PregelPendingOutcome>> LoadOutcomesAsync(
        PregelRunId runId,
        PregelCheckpointId baseCheckpointId,
        CancellationToken cancellationToken = default);
    ValueTask CommitBarrierAsync(PregelRunId runId, PregelBarrierCommit commit, CancellationToken cancellationToken = default);
}

public sealed class InMemoryPregelCheckpointStore : IPregelCheckpointStore
{
    private sealed class StoredRun(PregelCheckpoint checkpoint)
    {
        public readonly object Gate = new();
        public PregelCheckpoint Latest = checkpoint;
        public Dictionary<PregelCheckpointId, PregelCheckpoint> History { get; } = new() { [checkpoint.CheckpointId] = checkpoint };
        public Dictionary<(PregelCheckpointId, PregelInvocationId), PregelPendingOutcome> Outcomes { get; } = [];
    }

    private readonly Dictionary<PregelRunId, StoredRun> _runs = [];
    private readonly object _runsGate = new();

    public ValueTask<IReadOnlyList<PregelCheckpoint>> LoadHistoryAsync(PregelRunId runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = GetRun(runId);
        lock (run.Gate)
        {
            var history = new List<PregelCheckpoint>();
            var current = run.Latest;
            while (true)
            {
                history.Add(PregelSnapshotCopy.Checkpoint(current));
                if (current.ParentCheckpointId is not { } parent) break;
                current = run.History[parent];
            }
            history.Reverse();
            return ValueTask.FromResult<IReadOnlyList<PregelCheckpoint>>(history);
        }
    }

    public ValueTask CreateRunAsync(PregelCheckpoint initialCheckpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_runsGate)
        {
            if (!_runs.TryAdd(initialCheckpoint.RunId, new StoredRun(PregelSnapshotCopy.Checkpoint(initialCheckpoint))))
            {
                throw new PregelException("run_exists", $"Run '{initialCheckpoint.RunId}' already exists.");
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<PregelCheckpoint?> LoadLatestAsync(PregelRunId runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = GetRunOrNull(runId);
        if (run is null)
        {
            return ValueTask.FromResult<PregelCheckpoint?>(null);
        }

        lock (run.Gate)
        {
            return ValueTask.FromResult<PregelCheckpoint?>(PregelSnapshotCopy.Checkpoint(run.Latest));
        }
    }

    public ValueTask PutOutcomeAsync(
        PregelRunId runId,
        PregelPendingOutcome outcome,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = GetRun(runId);
        lock (run.Gate)
        {
            var key = (outcome.BaseCheckpointId, outcome.Invocation.LogicalInvocationId);
            if (run.Outcomes.TryGetValue(key, out var existing)
                && existing.Outcome is PregelInvocationOutcome.Succeeded or PregelInvocationOutcome.Skipped)
            {
                return ValueTask.CompletedTask;
            }

            run.Outcomes[key] = PregelSnapshotCopy.PendingOutcome(outcome);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<PregelPendingOutcome>> LoadOutcomesAsync(
        PregelRunId runId,
        PregelCheckpointId baseCheckpointId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = GetRun(runId);
        lock (run.Gate)
        {
            IReadOnlyList<PregelPendingOutcome> outcomes = run.Outcomes
                .Where(pair => pair.Key.Item1 == baseCheckpointId)
                .Select(pair => PregelSnapshotCopy.PendingOutcome(pair.Value))
                .OrderBy(outcome => outcome.Invocation.LogicalInvocationId.Value, StringComparer.Ordinal)
                .ToArray();
            return ValueTask.FromResult(outcomes);
        }
    }

    public ValueTask CommitBarrierAsync(
        PregelRunId runId,
        PregelBarrierCommit commit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = GetRun(runId);
        lock (run.Gate)
        {
            if (run.Latest.CheckpointId != commit.BaseCheckpointId)
            {
                throw new PregelException(
                    "checkpoint_conflict",
                    $"Expected checkpoint '{commit.BaseCheckpointId}', latest is '{run.Latest.CheckpointId}'.");
            }

            run.Latest = PregelSnapshotCopy.Checkpoint(commit.NextCheckpoint);
            run.History[run.Latest.CheckpointId] = run.Latest;
            foreach (var invocationId in commit.ConsumedOutcomeIds)
            {
                run.Outcomes.Remove((commit.BaseCheckpointId, invocationId));
            }
        }

        return ValueTask.CompletedTask;
    }

    private StoredRun GetRun(PregelRunId runId) =>
        GetRunOrNull(runId) ?? throw new PregelException("run_not_found", $"Run '{runId}' does not exist.");

    private StoredRun? GetRunOrNull(PregelRunId runId)
    {
        lock (_runsGate)
        {
            return _runs.GetValueOrDefault(runId);
        }
    }
}

/// <summary>Detached copies with the same JSON shape the durable store writes, so in-memory runs share nothing mutable.</summary>
internal static class PregelSnapshotCopy
{
    private static readonly JsonSerializerOptions JsonOptions = new(FilePregelCheckpointStore.JsonOptions)
    {
        WriteIndented = false
    };

    public static PregelCheckpoint Checkpoint(PregelCheckpoint source) => RoundTrip(source);
    public static PregelPendingOutcome PendingOutcome(PregelPendingOutcome source) => RoundTrip(source);
    private static T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(
        JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), JsonOptions)!;
}
