namespace Heron.Pregel.Automation;

public sealed partial class AutomationHost
{
    /// <summary>
    /// Queues a run of the saved task that executes only the chosen steps; the rest are recorded as skipped.
    /// The selection is saved with the run, so resuming or retrying it stays partial.
    /// </summary>
    public string StartSelectedRun(string taskId, IReadOnlySet<string> stepKeys)
    {
        ArgumentNullException.ThrowIfNull(stepKeys);
        return StartRunCore(taskId, "manual", null, null, null, selectedSteps: stepKeys)
            ?? throw new InvalidOperationException("任务正在运行、待审核或已被占用，请稍后重试");
    }
}
