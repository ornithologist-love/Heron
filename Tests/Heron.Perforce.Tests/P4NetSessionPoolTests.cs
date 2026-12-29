using FluentAssertions;
using Heron.Perforce.Net;
using Xunit;

namespace Heron.Perforce.Tests;

[Anchor("Docs/perforce.md#session-pool")]
public sealed class P4NetSessionPoolTests
{
    private static P4CallContext Context(string client, string directory = "root") =>
        new(client, Path.Combine(Path.GetTempPath(), "mock-p4-pool", directory))
            { User = "mock-user", Port = "mock-server:1666" };

    [Theory]
    [InlineData(null)]
    [InlineData("client")]
    [InlineData("user")]
    [InlineData("port")]
    public async Task OnlyCompleteMatchingIdentitiesCanShareSessionsAcrossDirectories(string? missing)
    {
        using var pool = new P4NetSessionPool<Session>(_ => new());
        var context = Context("mock-client");
        context = missing switch
        {
            "client" => context with { Client = null },
            "user" => context with { User = null },
            "port" => context with { Port = null },
            _ => context
        };
        using var first = await pool.AcquireAsync(context, default);
        using var child = await pool.AcquireAsync(context with { WorkingDirectory = Path.Combine(context.WorkingDirectory, "child") }, default);
        Assert.Equal(missing is null, ReferenceEquals(first.Session, child.Session));
        if (missing != null) return;

        using var account = await pool.AcquireAsync(context with { User = "other-user" }, default);
        using var endpoint = await pool.AcquireAsync(context with { Port = "other-server:1666" }, default);
        using var client = await pool.AcquireAsync(context with { Client = "other-client" }, default);
        new[] { first.Session, account.Session, endpoint.Session, client.Session }.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullPoolReleasesWaitersOnShutdownOrWhenASlotBecomesFree(bool shutdown)
    {
        var created = new List<Session>();
        using var pool = new P4NetSessionPool<Session>(_ =>
        {
            created.Count(session => session.DisposeCount == 0).Should().BeLessThan(P4NetSessionPool<Session>.Capacity);
            var session = new Session();
            created.Add(session);
            return session;
        });
        var leases = new List<P4NetSessionPool<Session>.Lease>();
        try
        {
            for (var index = 0; index < P4NetSessionPool<Session>.Capacity; index++)
                leases.Add(await pool.AcquireAsync(Context($"client-{index}"), default));
            var waiting = pool.AcquireAsync(Context("waiting"), default);
            waiting.IsCompleted.Should().BeFalse();
            if (shutdown)
            {
                pool.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
                foreach (var lease in leases) { lease.Dispose(); lease.Dispose(); }
                pool.Dispose();
                leases.Should().OnlyContain(lease => lease.Session.DisposeCount == 1);
                return;
            }
            using var cancellation = new CancellationTokenSource();
            var cancelled = pool.AcquireAsync(Context("cancelled"), cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            created.Should().OnlyContain(session => session.DisposeCount == 0);
            // Queued work for an existing identity can still enter a full pool.
            using (var same = await pool.AcquireAsync(Context("client-0"), default))
                same.Session.Should().BeSameAs(leases[0].Session);
            leases[0].Dispose();
            using var admitted = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            leases[0].Session.DisposeCount.Should().Be(1);
            leases.Skip(1).Should().OnlyContain(lease => lease.Session.DisposeCount == 0);
            created.Count(session => session.DisposeCount == 0).Should().Be(P4NetSessionPool<Session>.Capacity);
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    [Fact]
    public async Task LruAndExpiryOnlyEvictIdleSessions()
    {
        var clock = new Clock();
        using var pool = new P4NetSessionPool<Session>(_ => new(), clock);
        var sessions = new List<Session>();
        for (var index = 0; index < P4NetSessionPool<Session>.Capacity; index++)
        {
            using var lease = await pool.AcquireAsync(Context($"client-{index}"), default);
            sessions.Add(lease.Session);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        using (var reused = await pool.AcquireAsync(Context("client-0"), default))
            reused.Session.Should().BeSameAs(sessions[0]);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var replacement = await pool.AcquireAsync(Context("replacement"), default);
        sessions[1].DisposeCount.Should().Be(1);
        sessions.Where((_, index) => index != 1).Should().OnlyContain(session => session.DisposeCount == 0);

        clock.Advance(TimeSpan.FromHours(1));
        sessions[0].DisposeCount.Should().Be(1);
        replacement.Session.DisposeCount.Should().Be(0);
        using var rebuilt = await pool.AcquireAsync(Context("client-0"), default);
        rebuilt.Session.Should().NotBeSameAs(sessions[0]);
        replacement.Dispose();
        clock.Advance(TimeSpan.FromHours(1));
        replacement.Session.DisposeCount.Should().Be(1);
        rebuilt.Session.DisposeCount.Should().Be(0);
    }

    private sealed class Session : IDisposable
    {
        internal int DisposeCount;
        public void Dispose() => DisposeCount++;
    }

    private sealed class Clock : TimeProvider
    {
        private long _timestamp;
        private readonly List<ManualTimer> _timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }
        internal void Advance(TimeSpan duration)
        {
            _timestamp += duration.Ticks;
            foreach (var timer in _timers.ToArray()) timer.Fire();
        }
        private sealed class ManualTimer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            private long _next;
            private long _period;
            private bool _disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _next = clock.GetTimestamp() + dueTime.Ticks;
                _period = period.Ticks;
                return !_disposed;
            }
            internal void Fire()
            {
                if (_disposed || clock.GetTimestamp() < _next) return;
                _next = clock.GetTimestamp() + _period;
                callback(state);
            }
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
