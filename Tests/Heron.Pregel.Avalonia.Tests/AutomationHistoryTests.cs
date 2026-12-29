using Heron.Pregel.Automation;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

[Anchor("Docs/pregel.md#身份与宿主边界")]
public sealed class AutomationHistoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("heron-history-").FullName;
    private static readonly AutomationRunRecord Initial = new()
    {
        TaskId = "mock", RunId = "sample", Status = AutomationRunStatus.Queued, Revision = 1,
        RemoteRequestId = "request", QueuedAt = DateTimeOffset.UnixEpoch
    };

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task ExternalCompletionsDrainOnceAfterAllExecutionLeasesAreReleased()
    {
        var writer = new AutomationStore(_root);
        writer.Save(new AutomationDocument { Tasks = [new() { Id = Initial.TaskId, TemplateId = "mock" }] });
        var completed = Initial with { Status = AutomationRunStatus.Succeeded, OwnerProcessId = int.MaxValue };
        writer.Upsert(completed with { RunId = "old", RemoteRequestId = "old" });
        var calls = 0;
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AutomationHost(new(_root), Path.Combine(_root, "evidence"), true,
            null, null, null, schedulingEnabled: false)
        {
            OnExecutionsDrained = () => { Interlocked.Increment(ref calls); drained.TrySetResult(); }
        };
        host.RefreshExternalRuns();
        Assert.Equal(0, calls);
        using (var other = writer.TryAcquireExecution())
        {
            Assert.NotNull(other);
            using (var first = writer.TryAcquireExecution())
            {
                Assert.NotNull(first);
                writer.Upsert(completed);
                host.RefreshExternalRuns();
            }
            writer.Upsert(completed with { RunId = "parallel", RemoteRequestId = "second", Status = AutomationRunStatus.Failed });
            host.RefreshExternalRuns();
            Assert.Equal(0, calls);
        }
        host.RefreshExternalRuns();
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(writer.MarkRemoteReported(Initial.TaskId, Initial.RunId));
        host.RefreshExternalRuns();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void LiveUpdatesAndHistoryPruningPreserveUnfinishedAndUnreportedRuns()
    {
        var writer = new AutomationStore(_root);
        var reader = new AutomationStore(_root);
        var journal = Path.Combine(_root, "history", Initial.TaskId + ".jsonl");
        var other = Initial with { RunId = "other", RemoteRequestId = "other", Status = AutomationRunStatus.Succeeded,
            Steps = [new() { Key = "large", Detail = new string('x', 100_000) }] };
        writer.Upsert(other);
        writer.Upsert(Initial);
        var original = File.ReadAllBytes(journal);
        using var open = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var running = Initial with { Status = AutomationRunStatus.Running, Revision = 2,
            Steps = [new() { Key = "leaf", Detail = "梨" }] };
        writer.Upsert(running);
        Assert.Equal(running.Revision, reader.HistorySummaries(Initial.TaskId).Single(r => r.RunId == Initial.RunId).Revision);
        Assert.Equal("梨", reader.FindRemoteRun(Initial.TaskId, Initial.RemoteRequestId!)!.Steps.Single().Detail);
        writer.Upsert(running with { Revision = 3, Summary = "next" });
        Assert.Equal("next", new AutomationStore(_root).FindRun(Initial.TaskId, Initial.RunId)!.Summary);
        Assert.Equal(original, File.ReadAllBytes(journal));
        writer.Upsert(running with { Status = AutomationRunStatus.Succeeded, Revision = 4 });
        Assert.Equal(4, reader.FindRemoteRun(Initial.TaskId, Initial.RemoteRequestId!)!.Revision);
        Assert.Equal(other.Steps[0].Detail, reader.FindRun(other.TaskId, other.RunId)!.Steps.Single().Detail);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(journal)!));

        var unfinished = running with { RunId = "unfinished", RemoteRequestId = null };
        writer.Upsert(unfinished);
        var originalLine = File.ReadAllLines(journal).Single(line => line.Contains("\"unfinished\""));
        var completed = Initial with
        {
            Status = AutomationRunStatus.Succeeded, RemoteRequestId = null,
            Steps = [new() { Key = "stage", Children = [new() { Key = "leaf", Detail = "preserved" }] }]
        };
        var limit = AutomationStore.HistoryLimit;
        for (var i = 0; i <= limit; i++)
            writer.Upsert(completed with { RunId = $"done-{i}", QueuedAt = Initial.QueuedAt.AddMinutes(i + 1) });

        Assert.Contains(originalLine, File.ReadAllLines(journal));
        var history = reader.History(Initial.TaskId);
        Assert.Equal(limit + 3, history.Count);
        Assert.Contains(history, r => r.RunId == unfinished.RunId && r.Steps[0].Detail == "梨");
        Assert.Contains(history, r => r.RunId == other.RunId && !r.RemoteReportComplete);
        Assert.DoesNotContain(history, r => r.RunId == "done-0");
        Assert.Contains(history, r => r.RunId == $"done-{limit}" && r.Steps[0].Children[0].Detail == "preserved");
    }

    [Fact]
    public void FailedAtomicReplaceDoesNotLeaveATemporaryFile()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "occupied"));
        var error = Record.Exception(() => AutomationStore.WriteAtomic(directory.FullName, "sample"));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(_root));
    }
}
