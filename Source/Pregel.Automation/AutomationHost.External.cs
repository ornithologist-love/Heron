using System.Diagnostics;

namespace Heron.Pregel.Automation;

public sealed partial class AutomationHost
{
    private static readonly long ProcessStartedUtcTicks = ReadProcessStart();

    private static long ReadProcessStart()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static bool IsLive(AutomationRunRecord record) =>
        record is { IsFinished: false, Status: not AutomationRunStatus.AwaitingReview, OwnerIsAlive: true };
    private bool IsRunning(string taskId) => HistorySummaries(taskId).Any(IsLive);
    private readonly Dictionary<string, IReadOnlyList<AutomationRunRecord>> _observedHistory = new(StringComparer.Ordinal);

    /// <summary>Client and CLI read the same records; only the owning process executes and writes a run.</summary>
    public void RefreshExternalRuns()
    {
        bool changed;
        bool triggersChanged;
        lock (_gate)
        {
            changed = RefreshExternalRunsLocked();
            triggersChanged = RefreshTriggersLocked();
        }
        if (triggersChanged) Reschedule();
        else if (changed) Changed?.Invoke();
        NotifyIfDrained();
    }

    private bool RefreshExternalRunsLocked()
    {
        var changed = _store.ReloadIfChanged(ref _document);
        if (changed)
        {
            var ids = _document.Tasks.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _observedHistory.Keys.Where(id => !ids.Contains(id)).ToArray())
                _observedHistory.Remove(id);
        }
        foreach (var task in _document.Tasks)
        {
            var history = _store.HistorySummaries(task.Id);
            _observedHistory.TryGetValue(task.Id, out var previousHistory);
            // Snapshot reads use atomic generations. Only recovery can write, so a live
            // CLI never has to compete with the monitor for the cross-process mutex.
            var recovered = false;
            if (history.Any(run => !run.IsFinished && run.Status != AutomationRunStatus.AwaitingReview
                && !_active.ContainsKey(run.RunId) && !run.OwnerIsAlive))
            {
                using var update = _store.BeginUpdate();
                history = _store.HistorySummaries(task.Id);
                foreach (var run in history)
                    if (!_active.ContainsKey(run.RunId) && !ReferenceEquals(RecoverInterrupted(run, task), run)) recovered = true;
                if (recovered) history = _store.HistorySummaries(task.Id);
            }
            if (ReferenceEquals(history, previousHistory)) continue;
            if (recovered || previousHistory == null || previousHistory.Count != history.Count ||
                !previousHistory.Zip(history).All(pair => pair.First.RunId == pair.Second.RunId &&
                    pair.First.Revision == pair.Second.Revision && pair.First.Status == pair.Second.Status))
            {
                changed = true;
                // Ignore startup history, reports acknowledged after completion and our own Track callback.
                // A short-lived CLI may start and finish between two observations.
                if (OnExecutionsDrained != null && history.Any(run =>
                        (run.IsFinished || run.Status == AutomationRunStatus.AwaitingReview)
                        && run.OwnerProcessId > 0
                        && (run.OwnerProcessId != Environment.ProcessId || run.OwnerStartedUtcTicks != ProcessStartedUtcTicks)
                        && previousHistory?.Any(old => old.RunId == run.RunId
                            && (old.IsFinished || old.Status == AutomationRunStatus.AwaitingReview && !run.IsFinished)) != true))
                    _drainPending = true;
            }
            _observedHistory[task.Id] = history;
        }
        return changed;
    }

    private async Task MonitorExternalRunsAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(500, _lifetime.Token).ConfigureAwait(false);
                try
                {
                    RefreshExternalRuns();
                    lock (_gate)
                    {
                        foreach (var run in _active.Values.ToArray())
                        {
                            var count = _store.CancellationCount(run.Task.Id, run.Record.RunId);
                            while (run.CancellationRequests < count)
                            {
                                run.CancellationRequests++;
                                Cancel(run.Task.Id, run.Record.RunId);
                            }
                        }
                    }
                    if (_schedulingEnabled) await Scripts.RefreshRegistrationsAsync(_lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
                catch (Exception error) { Serilog.Log.Warning(error, "[Automation] external run refresh failed"); }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }
}
