using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Heron.ClientFramework.Infrastructure;

public sealed record HostMemoryBudgetOptions(ulong PrivateCommitBytes)
{
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan RecentInput { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaximumInputDelay { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromMinutes(3);
    public ulong GrowthBytes { get; init; } = 64 * 1024 * 1024;
}

public readonly record struct HostMemoryReclamation(ulong PrivateBefore, ulong? PrivateAfter, long HeapBefore,
    long HeapAfter, int ReleasedPages, TimeSpan Elapsed, TimeSpan GcElapsed, TimeSpan GcPause);

/// <summary>Serializes host-initiated compaction. Never synchronously waits for the UI thread.</summary>
public static class HostMemoryReclaimer
{
    internal static readonly SemaphoreSlim Gate = new(1, 1);
    private static long? _lastCollection;

    /// <summary>Opportunistic compaction (e.g. idle/tray); skip if in progress or recently collected.</summary>
    public static bool TryCompact()
    {
        if (!Gate.Wait(0)) return false;
        try
        {
            if (_lastCollection is { } previous && Stopwatch.GetElapsedTime(previous) < TimeSpan.FromSeconds(30)) return false;
            Compact();
            return true;
        }
        finally { Gate.Release(); }
    }

    internal static void Compact()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _lastCollection = Stopwatch.GetTimestamp();
    }
}

/// <summary>Windows private-commit pressure monitor, not an allocation limit.</summary>
public sealed class HostMemoryBudget : IDisposable
{
    private readonly HostMemoryBudgetOptions _options;
    private readonly Func<ulong?> _read;
    private readonly Func<TimeSpan?> _idle;
    private readonly Func<CancellationToken, ValueTask<int>> _release;
    private readonly TimeProvider _clock;
    private readonly Action _collect;
    private readonly Action<HostMemoryReclamation>? _report;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ITimer _timer;
    private readonly object _lifecycle = new();
    private bool _disposed, _started;
    private long? _deferred, _lastCollection;
    private ulong _after;

    public HostMemoryBudget(HostMemoryBudgetOptions options, Func<CancellationToken, ValueTask<int>> release,
        Action<HostMemoryReclamation>? report = null, Func<ulong?>? readPrivateCommit = null,
        Func<TimeSpan?>? inputIdle = null, TimeProvider? clock = null, Action? collect = null)
    {
        if (options.PrivateCommitBytes == 0 || options.SampleInterval <= TimeSpan.Zero || options.RecentInput < TimeSpan.Zero ||
            options.MaximumInputDelay < TimeSpan.Zero || options.Cooldown < TimeSpan.Zero || options.GrowthBytes == 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        _options = options;
        _release = release;
        _report = report;
        _read = readPrivateCommit ?? ReadPrivateCommit;
        _idle = inputIdle ?? ReadInputIdle;
        _clock = clock ?? TimeProvider.System;
        _collect = collect ?? HostMemoryReclaimer.Compact;
        _timer = _clock.CreateTimer(_ => _ = RunAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            _timer.Change(_options.SampleInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RunAsync()
    {
        CancellationToken token;
        lock (_lifecycle)
        {
            if (_disposed) return;
            token = _lifetime.Token;
        }
        var delay = _options.SampleInterval;
        try { delay = await CheckAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Serilog.Log.ForContext<HostMemoryBudget>().Warning(error, "Host memory budget check failed"); }
        finally
        {
            lock (_lifecycle)
                if (!_disposed) _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    internal async ValueTask<TimeSpan> CheckAsync(CancellationToken token = default)
    {
        if (_read() is not { } before) return _options.SampleInterval;
        // Native buffers can be released after GC returns. Once below budget,
        // measure new growth from the lower sample, not the startup peak.
        if (before < _options.PrivateCommitBytes && before < _after) _after = before;
        var now = _clock.GetTimestamp();
        if (before < _options.PrivateCommitBytes || (_lastCollection is { } last &&
            _clock.GetElapsedTime(last, now) < _options.Cooldown &&
            (before <= _after || before - _after < _options.GrowthBytes)))
        {
            _deferred = null;
            return _options.SampleInterval;
        }

        if (_idle() is { } idle && idle < _options.RecentInput)
        {
            var remaining = _options.MaximumInputDelay - _clock.GetElapsedTime(_deferred ??= now, now);
            if (remaining > TimeSpan.Zero)
                return new[] { remaining, _options.SampleInterval, _options.RecentInput - idle }.Min();
        }
        _deferred = null;

        await HostMemoryReclaimer.Gate.WaitAsync(token).ConfigureAwait(false);
        HostMemoryReclamation result;
        try
        {
            var start = Stopwatch.GetTimestamp();
            var heapBefore = GC.GetTotalMemory(false);
            // The release callback marshals only view detachment to the UI dispatcher.
            int pages;
            try { pages = await _release(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                pages = -1;
                Serilog.Log.ForContext<HostMemoryBudget>().Warning(error, "Hidden page release failed before memory budget compaction");
            }
            // Some dispatcher awaitables resume inline on the UI thread. Force GC onto a worker.
            var (gcElapsed, gcPause) = await Task.Run(() =>
            {
                var gcStart = Stopwatch.GetTimestamp();
                var pauseBefore = GC.GetTotalPauseDuration();
                _collect();
                return (Stopwatch.GetElapsedTime(gcStart), GC.GetTotalPauseDuration() - pauseBefore);
            }, token).ConfigureAwait(false);
            _lastCollection = _clock.GetTimestamp();
            var after = _read();
            _after = after ?? before;
            result = new(before, after, heapBefore, GC.GetTotalMemory(false), pages, Stopwatch.GetElapsedTime(start), gcElapsed, gcPause);
        }
        finally { HostMemoryReclaimer.Gate.Release(); }
        _report?.Invoke(result);
        return _options.SampleInterval;
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
        // Leave _lifetime undisposed (timerless CTS) so an in-flight RunAsync cannot hit ObjectDisposedException.
        _lifetime.Cancel();
    }

    private static ulong? ReadPrivateCommit() => OperatingSystem.IsWindows() &&
        GetProcessMemoryInfo(new IntPtr(-1), out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) ? (ulong)counters.PrivateUsage : null;

    // Session input also covers native child windows (e.g. WebView). The subtraction handles the 32-bit tick rollover.
    private static TimeSpan? ReadInputIdle()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return OperatingSystem.IsWindows() && GetLastInputInfo(ref input)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount64 - input.Tick)) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [DllImport("psapi.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInput input);
}
