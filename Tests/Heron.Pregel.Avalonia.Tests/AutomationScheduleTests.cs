using Heron.Pregel.Automation;
using Heron.Pregel.Avalonia.ViewModels;
using Xunit;

namespace Heron.Pregel.Avalonia.Tests;

[Anchor("Docs/pregel-avalonia.md#周期与单次调度")]
public sealed class AutomationScheduleTests
{
    [Fact]
    public void EditorPreservesPhaseAndExhaustedOnceDoesNotRepeat()
    {
        var start = new DateTimeOffset(2032, 3, 2, 10, 7, 0, TimeSpan.Zero);
        var interval = new AutomationTrigger("00:00") { Frequency = "interval", AnchorUtc = start, IntervalMinutes = 30 };
        var restored = new AutomationScheduleViewModel(interval, () => {}, _ => {}).Build();
        Assert.Equal(start.AddMinutes(30), restored.NextOccurrence(start.AddMinutes(13)));
        Assert.Equal(start.AddMinutes(510), restored.NextOccurrence(start.AddHours(8)));
        Assert.True(interval.IsEquivalentTo(interval with { AnchorUtc = start.AddHours(1) }));
        Assert.NotNull((interval with { IntervalMinutes = 0 }).Validate());
        var once = new AutomationTrigger("10:07") { Frequency = "once", OnceDate = new(2032, 3, 2), TimeZoneId = "UTC" };
        Assert.Equal(start, once.NextOccurrence(start.AddDays(-2)));
        Assert.Equal(DateTimeOffset.MaxValue, once.NextOccurrence(start));
        Assert.Equal(start.AddMinutes(30), AutomationSchedules.NextOccurrence([once, interval], start));
    }
    [Fact]
    public async Task SleepCoalescesIntervalAndExpiredOnceReleasesBackgroundExecution()
    {
        var root = Directory.CreateTempSubdirectory("schedule-test-");
        try
        {
            var now = new DateTime(2032, 3, 2, 10, 0, 0, DateTimeKind.Local);
            Action<bool>? power = null;
            var lease = new Lease();
            var store = new AutomationStore(root.FullName);
            await using var host = new AutomationHost(store, root.FullName, true, null, () => now,
                callback => { power = callback; return lease; });
            using var registration = host.RegisterTemplate(new MockTemplate());
            var task = new AutomationTask { TemplateId = "mock.interval", Name = "fruit", ScheduleEnabled = true,
                Trigger = new AutomationTrigger("00:00") { Frequency = "interval", IntervalMinutes = 15, AnchorUtc = new DateTimeOffset(now) } };
            host.Save(task);
            Assert.NotNull(power);
            power(true);
            now = now.AddHours(8);
            power(false);
            var skipped = Assert.Single(store.History(task.Id));
            Assert.Equal(AutomationRunStatus.Skipped, skipped.Status);
            Assert.Contains("32", skipped.Summary);
            Assert.Equal(now.AddMinutes(15), host.Tasks.Single().NextRun);
            host.Save(task with { Trigger = new AutomationTrigger("11:00") { Frequency = "once", OnceDate = DateOnly.FromDateTime(now) } });
            Assert.Null(host.Tasks.Single().NextRun);
            Assert.True(lease.Released);
        }
        finally { root.Delete(true); }
    }

    private sealed class Lease : IDisposable
    {
        public bool Released { get; private set; }
        public void Dispose() => Released = true;
    }

    private sealed class MockTemplate : IAutomationTemplate
    {
        public string Id => "mock.interval";
        public IReadOnlyList<AutomationField> Fields => [];
        public IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task) => [];
        public Task<AutomationRunResult> RunAsync(AutomationRunContext context, CancellationToken token) =>
            throw new InvalidOperationException("No replay on wake");
    }
}
