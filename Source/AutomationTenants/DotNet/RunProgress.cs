using Heron.Pregel.Automation;

namespace Heron.AutomationTenants;

// Only an active graph's last acknowledged steps are kept in memory. No artifact
// list, log contents or extra copy of the native record goes into the journal.
internal sealed record RunProgress(string RunId, long Revision, string Summary, string Warning,
    IReadOnlyList<AutomationStepRecord> Steps)
{
    internal sealed record Change(int[] Path, AutomationStepRecord Step);
    internal sealed record Delta(long BaseRevision, long Revision, string Summary, string Warning, List<Change> Steps);

    public static AutomationRunRecord View(AutomationRunRecord record) =>
        record.Status is AutomationRunStatus.Running or AutomationRunStatus.Queued
            ? record with { Artifacts = [], EvidenceDirectories = [], ArtifactPath = null, Subgraph = null }
            : record;

    public static RunProgress? Capture(AutomationRunRecord record) =>
        record.Status == AutomationRunStatus.Running
            ? new(record.RunId, record.Revision, record.Summary, record.Warning, record.Steps)
            : null;

    // A changed topology needs a new baseline. Otherwise transmit just the
    // changed nodes, never a stage's unchanged children or sibling branches.
    public Delta? Diff(AutomationRunRecord record)
    {
        if (record.RunId != RunId || record.Status != AutomationRunStatus.Running || record.Revision <= Revision)
            return null;
        var changes = new List<Change>();
        return Compare(Steps, record.Steps, [], changes)
            ? new(Revision, record.Revision, record.Summary, record.Warning, changes)
            : null;
    }

    private static bool Compare(IReadOnlyList<AutomationStepRecord> before, IReadOnlyList<AutomationStepRecord> after,
        List<int> path, List<Change> changes)
    {
        if (before.Count != after.Count) return false;
        for (var i = 0; i < before.Count; i++)
        {
            var old = before[i];
            var step = after[i];
            if (ReferenceEquals(old, step)) continue;
            if (old.Key != step.Key || step.Key.Length == 0) return false;
            path.Add(i);
            if (old != step with { Children = old.Children, DependsOn = old.DependsOn, NodeIds = old.NodeIds, RecoveryFrom = old.RecoveryFrom }
                || !(old.DependsOn ?? []).SequenceEqual(step.DependsOn ?? [])
                || !old.NodeIds.SequenceEqual(step.NodeIds) || !old.RecoveryFrom.SequenceEqual(step.RecoveryFrom))
                changes.Add(new(path.ToArray(), step with { Children = [] }));
            if (!Compare(old.Children, step.Children, path, changes)) return false;
            path.RemoveAt(path.Count - 1);
        }
        return true;
    }
}
