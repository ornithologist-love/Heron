using Heron.ClientFramework.Infrastructure;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md#宿主内存预算")]
public sealed class HostMemoryBudgetTests
{
    private static readonly HostMemoryBudgetOptions Options = new(1000) { GrowthBytes = 64 };

    [Fact]
    public async Task BelowBudgetDoesNotCollectAndEqualityTriggers()
    {
        ulong commit = Options.PrivateCommitBytes - 1;
        var count = 0;
        using var budget = New(new Clock(), () => commit, () => count++);
        await budget.CheckAsync();
        Assert.Equal(0, count);
        commit++;
        await budget.CheckAsync();
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ContinuousInputCannotPostponePastDeadline()
    {
        var clock = new Clock();
        var count = 0;
        using var budget = New(clock, () => Options.PrivateCommitBytes, () => count++, () => TimeSpan.Zero);
        var elapsed = TimeSpan.Zero;
        while (elapsed < Options.MaximumInputDelay)
        {
            var next = await budget.CheckAsync();
            Assert.Equal(0, count);
            Assert.InRange(next, TimeSpan.FromTicks(1), Options.MaximumInputDelay - elapsed);
            elapsed += next;
            clock.Advance(next);
        }
        await budget.CheckAsync();
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task CooldownSuppressesRepeatedCollectionUntilDeadline()
    {
        var clock = new Clock();
        var count = 0;
        using var budget = New(clock, () => Options.PrivateCommitBytes, () => count++);
        await budget.CheckAsync();
        clock.Advance(Options.Cooldown - TimeSpan.FromMilliseconds(1));
        await budget.CheckAsync();
        Assert.Equal(1, count);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await budget.CheckAsync();
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task DelayedReleaseBelowBudgetResetsGrowthBaseline()
    {
        ulong commit = 2000;
        var count = 0;
        using var budget = New(new Clock(), () => commit, () => count++);
        await budget.CheckAsync();
        commit = Options.PrivateCommitBytes - 1;
        await budget.CheckAsync();
        commit += Options.GrowthBytes - 1;
        await budget.CheckAsync();
        Assert.Equal(1, count);
        commit++;
        await budget.CheckAsync();
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task GrowthIsMeasuredAgainstPostCollectionPrivateCommit()
    {
        var clock = new Clock();
        ulong commit = 2000;
        var count = 0;
        using var budget = New(clock, () => commit, () => { commit = Options.PrivateCommitBytes; count++; });
        await budget.CheckAsync();
        commit += Options.GrowthBytes - 1;
        await budget.CheckAsync();
        Assert.Equal(1, count);
        commit++;
        await budget.CheckAsync();
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task ReleaseCompletesBeforeGcAndReentrantOpportunisticGcSkips()
    {
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = false;
        HostMemoryReclamation? result = null;
        using var budget = new HostMemoryBudget(Options, _ => new(release.Task), sample => result = sample,
            () => Options.PrivateCommitBytes, () => null, new Clock(), () => called = true);
        var pending = budget.CheckAsync();
        Assert.False(called);
        Assert.False(HostMemoryReclaimer.TryCompact());
        release.SetResult(2);
        await pending;
        Assert.True(called);
        Assert.Equal(2, result!.Value.ReleasedPages);
    }

    [Fact]
    public async Task FailedReadingDoesNotReleaseOrCollect()
    {
        using var budget = new HostMemoryBudget(Options, _ => throw new InvalidOperationException("Unexpected release"),
            readPrivateCommit: () => null, collect: () => throw new InvalidOperationException("Unexpected GC"));
        Assert.Equal(Options.SampleInterval, await budget.CheckAsync());
    }

    [Fact]
    public async Task MissingAfterReadingStillEntersCooldown()
    {
        var reads = 0;
        var count = 0;
        using var budget = New(new Clock(), () => ++reads == 2 ? null : Options.PrivateCommitBytes, () => count++);
        await budget.CheckAsync();
        await budget.CheckAsync();
        Assert.Equal(1, count);
    }

    private static HostMemoryBudget New(Clock clock, Func<ulong?> read, Action collect, Func<TimeSpan?>? idle = null) =>
        new(Options, _ => ValueTask.FromResult(0), readPrivateCommit: read, inputIdle: idle ?? (() => null), clock: clock, collect: collect);

    private sealed class Clock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }
}
