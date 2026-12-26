namespace Heron.Perforce.Net;

/// <summary>Bounded identity cache. A lease covers both queued and executing commands.</summary>
internal sealed class P4NetSessionPool<TSession> : IDisposable where TSession : class, IDisposable
{
    internal const int Capacity = 5;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<SessionKey, Entry> _entries = new();
    private readonly Func<P4CallContext, TSession> _create;
    private readonly TimeProvider _clock;
    private ITimer? _timer;
    private bool _disposed;
    private TaskCompletionSource _changed = NewSignal();

    internal P4NetSessionPool(Func<P4CallContext, TSession> create, TimeProvider? clock = null)
    {
        _create = create;
        _clock = clock ?? TimeProvider.System;
    }

    private readonly record struct SessionKey(string? Port, string? User, string? Client, string? Directory)
    {
        internal static SessionKey For(P4CallContext context)
        {
            // Unresolved P4CONFIG identities must not cross directory boundaries.
            string? directory = null;
            if (string.IsNullOrEmpty(context.Port) || string.IsNullOrEmpty(context.User)
                || string.IsNullOrEmpty(context.Client))
            {
                directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
                if (OperatingSystem.IsWindows()) directory = directory.ToUpperInvariant();
            }
            return new(context.Port, context.User, context.Client, directory);
        }
    }

    private sealed class Entry(P4CallContext context, TSession session)
    {
        internal P4CallContext Context { get; } = context;
        internal TSession Session { get; } = session;
        internal int Users;
        internal long IdleSince;
    }

    internal sealed class Lease(TSession session, Action release) : IDisposable
    {
        internal TSession Session { get; } = session;
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    internal async Task<Lease> AcquireAsync(P4CallContext context, CancellationToken token)
    {
        var key = SessionKey.For(context);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task wait;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_entries.TryGetValue(key, out var entry))
                {
                    if (_entries.Count == Capacity)
                    {
                        var oldest = _entries.Where(pair => pair.Value.Users == 0)
                            .OrderBy(pair => pair.Value.IdleSince).FirstOrDefault();
                        if (oldest.Value != null) Remove(oldest.Key, oldest.Value);
                    }
                    if (_entries.Count < Capacity)
                    {
                        _timer ??= _clock.CreateTimer(_ => EvictIdle(), null,
                            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                        entry = new Entry(context, _create(context));
                        _entries.Add(key, entry);
                    }
                }
                if (entry != null)
                {
                    entry.Users++;
                    var owned = entry;
                    return new Lease(entry.Session, () => Release(key, owned));
                }
                // Capture under the same lock as release to avoid missing a freed slot.
                wait = _changed.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void Release(SessionKey key, Entry entry)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry)) return;
            if (--entry.Users != 0) return;
            entry.IdleSince = _clock.GetTimestamp();
            SignalChanged();
        }
    }

    internal void Visit(Action<P4CallContext, TSession> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var entry in _entries.Values) action(entry.Context, entry.Session);
        }
    }

    private void EvictIdle()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = _clock.GetTimestamp();
            foreach (var pair in _entries.Where(pair => pair.Value.Users == 0
                         && _clock.GetElapsedTime(pair.Value.IdleSince, now) >= IdleTimeout).ToArray())
                Remove(pair.Key, pair.Value);
        }
    }

    // Idle workers never call back into the pool. Join before freeing the slot so native
    // connections and pump threads also obey the cap, including during LRU replacement.
    private void Remove(SessionKey key, Entry entry)
    {
        entry.Session.Dispose();
        _entries.Remove(key);
        SignalChanged();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void SignalChanged()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    public void Dispose()
    {
        TSession[] sessions;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            sessions = _entries.Values.Select(entry => entry.Session).ToArray();
            _entries.Clear();
            SignalChanged();
        }
        // Active cancellation callbacks may finish their lease; do not join under the gate.
        foreach (var session in sessions) session.Dispose();
    }
}
