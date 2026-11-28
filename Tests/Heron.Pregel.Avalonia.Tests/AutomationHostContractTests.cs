using Heron.Pregel.Automation;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

[Anchor("Docs/pregel.md#身份与宿主边界")]
public sealed class AutomationHostContractTests
{
    [Fact]
    public async Task LoadedScriptsExposeOnlyTheirCapabilities_AndPlainScriptsCannotQueueASelection()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-script-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var plainPath = Path.Combine(root, "Plain.csx");
            await File.WriteAllTextAsync(plainPath, """
                return new Plain();
                sealed class MockInput { }
                [TemplateId("mock.plain")]
                sealed class Plain : AutomationTemplate<MockInput>
                {
                    protected override IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task, MockInput input) => [];
                    protected override Task<AutomationRunResult> RunAsync(AutomationRunContext context, MockInput input, CancellationToken token) =>
                        throw new InvalidOperationException("A selected run must not execute this script");
                }
                """);
            var graphPath = Path.Combine(root, "Graph.csx");
            await File.WriteAllTextAsync(graphPath, """
                return Pregel.Define<string>("mock-graph").Then(new MockStep().Pass).Compile();
                sealed class MockStep
                {
                    public string Pass(string input, PregelNodeContext context, CancellationToken token) => input;
                }
                """);

            var store = new AutomationStore(Path.Combine(root, "store"));
            await using var host = new AutomationHost(store, Path.Combine(root, "evidence"), true, null, null, null, schedulingEnabled: false);
            await host.Scripts.OpenDirectoryAsync(root);
            var plainId = await host.Scripts.LoadAsync(plainPath);
            var graphId = await host.Scripts.LoadAsync(graphPath);
            var plain = Assert.IsType<AutomationScriptTemplate>(host.Templates.Single(template => template.Id == plainId));
            var graph = Assert.IsType<AutomationScriptTemplate>(host.Templates.Single(template => template.Id == graphId));
            Assert.False(plain.SupportsGraph);
            Assert.False(plain.SupportsReview);
            Assert.False(plain.SupportsReexecution);
            Assert.True(graph.SupportsGraph);
            Assert.True(graph.SupportsReview);
            Assert.True(graph.SupportsReexecution);

            var task = new AutomationTask { Id = "mock-task", Name = "Mock task", TemplateId = plainId };
            host.Save(task);
            var failure = Assert.Throws<InvalidOperationException>(() => host.StartSelectedRun(task.Id, new HashSet<string> { "mock-step" }));
            Assert.Contains("只有 Graph 流程", failure.Message);
            Assert.Empty(host.History(task.Id));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExternalHistoryChangesAndRecoveryNotifyTheTaskProjection()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-external-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var task = new AutomationTask { Id = "mock-task", Name = "Mock task", TemplateId = "mock-template" };
            var writer = new AutomationStore(root);
            writer.Save(new AutomationDocument { Tasks = [task] });
            var queued = DateTimeOffset.UtcNow;
            var first = new AutomationRunRecord { TaskId = task.Id, RunId = "first", QueuedAt = queued,
                Status = AutomationRunStatus.Succeeded, Revision = 1 };
            writer.Upsert(first);
            await using var host = new AutomationHost(new AutomationStore(root), Path.Combine(root, "evidence"), true,
                null, null, null, schedulingEnabled: false);
            Assert.Equal(first.RunId, Assert.Single(host.Tasks).Last?.RunId);

            var recovered = new TaskCompletionSource<AutomationRunRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            var olderChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Changed += () =>
            {
                if (host.Tasks.Single().Last is { RunId: "second", Status: AutomationRunStatus.Cancelled } last)
                    recovered.TrySetResult(last);
                if (host.HistorySummaries(task.Id).Any(run => run.RunId == first.RunId && run.Revision == 2))
                    olderChanged.TrySetResult();
            };
            writer.Upsert(first with { RunId = "second", QueuedAt = queued.AddMinutes(1), Status = AutomationRunStatus.Running });
            host.RefreshExternalRuns();
            var latest = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, latest.Revision);
            Assert.Empty(Assert.Single(host.Tasks).CurrentRuns);

            writer.Upsert(first with { Revision = 2, Summary = "externally updated" });
            host.RefreshExternalRuns();
            await olderChanged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(latest.RunId, Assert.Single(host.Tasks).Last?.RunId);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
