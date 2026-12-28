namespace Heron.Pregel;

public sealed partial class PregelEngine
{
    /// <summary>
    /// Publishes a terminal failure for a run its owner stopped driving (process exit, store or scheduling error).
    /// Finally is not executed: the owner is gone. A run already in cleanup keeps its body result and cleanup errors
    /// in the message. Terminal and interrupted runs are returned unchanged; any other stored status is closed as Failed.
    /// The result can be continued with <see cref="CreateReexecutionAsync"/>.
    /// </summary>
    public async ValueTask<PregelRunResult?> CloseStoppedRunAsync(PregelRunId runId, PregelError reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var latest = await _store.LoadLatestAsync(runId, cancellationToken).ConfigureAwait(false);
        if (latest is null) return null;
        if (latest.Status is PregelRunStatus.Completed or PregelRunStatus.Failed or PregelRunStatus.Cancelled
            or PregelRunStatus.Interrupted)
            return new(latest.Status, latest.RunId, latest.CheckpointId, latest, latest.Error, latest.Interrupt);
        return latest.Finalization is null
            ? await CommitTerminalAsync(latest, PregelRunStatus.Failed, reason, CancellationToken.None).ConfigureAwait(false)
            : await EndFinallyAsync(latest, reason).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes the terminal status after the single best-effort Finally pass. Without cleanup errors the run keeps
    /// its body status. A cleanup failure makes the run Failed. Stopping cleanup without a node failure preserves a
    /// cancelled body status. The message keeps the body cause first and then lists the cleanup errors.
    /// </summary>
    private async ValueTask<PregelRunResult> EndFinallyAsync(PregelCheckpoint checkpoint, PregelError? stop)
    {
        var finalization = checkpoint.Finalization!;
        var cleanup = finalization.Errors.Select(pair => $"{pair.Key}: {pair.Value.Message}").ToList();
        var extraStop = stop != null && !finalization.Errors.Values.Contains(stop);
        if (extraStop) cleanup.Add(stop!.Message);
        if (cleanup.Count == 0)
            return await CommitTerminalAsync(checkpoint, finalization.Status, finalization.Error, CancellationToken.None).ConfigureAwait(false);
        var status = finalization.Status == PregelRunStatus.Cancelled && stop?.Code == "finalization_cancelled"
            && finalization.Errors.Count == 0
            ? PregelRunStatus.Cancelled : PregelRunStatus.Failed;
        var body = finalization.Status switch
        {
            PregelRunStatus.Failed => finalization.Error?.Message ?? "正文执行失败",
            PregelRunStatus.Cancelled => finalization.Error?.Message ?? "正文已取消",
            _ => "正文已完成"
        };
        var details = finalization.Error?.Details?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<string, string>();
        foreach (var (node, nodeError) in finalization.Errors) details["finalization." + node.Value] = nodeError.Message;
        if (extraStop) details["finalization.stop"] = stop!.Message;
        var error = new PregelError(
            finalization.Status == PregelRunStatus.Failed && finalization.Error != null ? finalization.Error.Code
                : stop?.Code ?? "finalization_failed",
            $"{body}；收尾失败：{string.Join("；", cleanup)}", details);
        return await CommitTerminalAsync(checkpoint, status, error, CancellationToken.None).ConfigureAwait(false);
    }

    private static IReadOnlyList<PregelWrite> CompletionWrites(CompiledPregelGraph graph, PregelInvocation invocation) =>
        (graph.OutgoingEdges.GetValueOrDefault(invocation.NodeId) ?? []).Select((edge, index) =>
            new PregelWrite(invocation.LogicalInvocationId, invocation.NodeId, edge.ChannelId, index,
                graph.Channels[edge.ChannelId].EncodeUpdateObject(PregelUnit.Value))).ToArray();
}
