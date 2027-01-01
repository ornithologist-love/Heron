namespace Heron.ClientFramework.Plugins;

public enum PluginState { Discovered, Starting, Running, Stopping, Disabled, RestartRequired, Failed }

/// <summary>The adapter owns module instances, local DI, registrations and the assembly session.</summary>
public interface IPluginInstance : IAsyncDisposable
{
    bool CanReload => false;
#if DEBUG
    bool CanReloadForDevelopment => CanReload;
    bool TryPrepareDevelopmentReload() => CanReloadForDevelopment;
#endif
    Task StartAsync(CancellationToken cancellationToken);
    /// <summary>Must await all owned work. On failure retain resources for a later stop attempt.</summary>
    Task StopAsync(CancellationToken cancellationToken);
}

public sealed record PluginStatus(string Id, PluginState State, string? Error, string Version = "", bool EnabledNextStart = true, string DisplayName = "")
{
    public string Description { get; init; } = "";
    public bool EnabledByDefault { get; init; } = true;
    public bool CanRestart { get; init; }
}

/// <summary>Raised when the running plugin failed to stop before the staged candidate was tried.</summary>
public sealed class PluginStopFailedException(string pluginId, Exception inner)
    : InvalidOperationException($"无法停止正在运行的插件 '{pluginId}'，待更新版本已保留并将于下次启动时生效：{inner.Message}", inner)
{
    public string PluginId { get; } = pluginId;
}

/// <summary>Serializes transitions; never releases a provider while an active consumer still owns it.</summary>
public sealed class PluginLifecycle : IAsyncDisposable
{
    private sealed class Entry(PluginManifest manifest)
    {
        public PluginManifest Manifest { get; } = manifest;
        public PluginState State = PluginState.Discovered;
        public IPluginInstance? Instance;
        public string? Error;
    }
    private PluginResolution _resolution;
    private readonly Dictionary<string, Entry> _entries;
    private Func<PluginManifest, IPluginInstance> _factory;
    private readonly SemaphoreSlim _gate = new(1);
    private bool _disposed;
    private Entry? _failedReplacement;
    private readonly HashSet<string> _disabled;

    public PluginLifecycle(PluginResolution resolution, Func<PluginManifest, IPluginInstance> factory, IEnumerable<string>? disabled = null)
    {
        _resolution = resolution;
        _disabled = PluginEnablementStore.Blocked(resolution, disabled ?? []);
        _factory = factory;
        _entries = resolution.LoadOrder.ToDictionary(p => p.Id, p => new Entry(p) { State = _disabled.Contains(p.Id) ? PluginState.Disabled : PluginState.Discovered }, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<PluginStatus> GetStatus() => _resolution.LoadOrder.Select(p =>
    {
        var entry = _entries[p.Id];
        return new PluginStatus(p.Id, entry.State, entry.Error, p.Version, DisplayName: p.DisplayName)
        {
            CanRestart = CanRestart(entry),
        };
    }).ToArray();

    public async Task EnableAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.ContainsKey(id)) throw new KeyNotFoundException(id);
            var started = new List<Entry>();
            async Task Start(string key)
            {
                var entry = _entries[key];
                if (entry.State == PluginState.Running) return;
                if (string.Equals(_failedReplacement?.Manifest.Id, entry.Manifest.Id, StringComparison.OrdinalIgnoreCase) ||
                    entry.State == PluginState.RestartRequired || entry.Instance != null)
                    throw new InvalidOperationException($"Plugin '{key}' requires restart or completion of its previous stop.");
                foreach (var dependency in _resolution.Dependencies[key])
                {
                    var optional = entry.Manifest.Dependencies.Single(d => d.Id.Equals(dependency, StringComparison.OrdinalIgnoreCase)).Optional;
                    if (!optional) { await Start(dependency); continue; }
                    if (_disabled.Contains(dependency)) continue;
                    var checkpoint = started.Count;
                    try { await Start(dependency); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        // Optional capability failure must not prevent an independent consumer from starting.
                        foreach (var partial in started.Skip(checkpoint).Reverse())
                        {
                            if (HasConsumer(partial.Manifest.Id)) continue;
                            await Stop(partial, CancellationToken.None);
                            if (partial.State == PluginState.Starting) partial.State = PluginState.Failed;
                            partial.Error ??= error.Message;
                        }
                        started.RemoveRange(checkpoint, started.Count - checkpoint);
                    }
                }
                started.Add(entry); // Include partially started instances in rollback.
                await StartInstanceAsync(entry, _factory, cancellationToken);
            }
            try { await Start(id); _disabled.ExceptWith(started.Select(e => e.Manifest.Id).Append(id)); }
            catch (Exception error)
            {
                var failures = new List<Exception> { error };
                foreach (var entry in started.AsEnumerable().Reverse())
                {
                    if (HasConsumer(entry.Manifest.Id)) continue;
                    try { await Stop(entry, CancellationToken.None); }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                    if (entry.State == PluginState.Starting) entry.State = PluginState.Failed;
                    entry.Error ??= error.Message;
                }
                if (failures.Count > 1) throw new AggregateException("Plugin activation and rollback failed.", failures);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private static async Task StartInstanceAsync(Entry entry, Func<PluginManifest, IPluginInstance> factory,
        CancellationToken token)
    {
        entry.State = PluginState.Starting;
        entry.Error = null;
        entry.Instance = factory(entry.Manifest);
        await entry.Instance.StartAsync(token);
        entry.State = PluginState.Running;
    }

    // Optional consumers resolve revocable handles. Required consumers retain the provider.
    private bool CanRestart(Entry entry) =>
        _failedReplacement == null && entry.State == PluginState.Running &&
        entry.Manifest.UpdateMode == "hot_reload" && entry.Instance?.CanReload == true &&
        !HasConsumer(entry.Manifest.Id);

    /// <summary>Recreate a running plugin from its active package without changing the version graph.</summary>
    public async Task<bool> TryRestartAsync(string id, Action? onStarted = null)
    {
        await _gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(id, out var entry) || entry.State != PluginState.Running) return false;
            return await TryReplaceAsync(entry.Manifest, _factory, enabled: true, commit: null, onStarted);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Switch a single version without replacing unrelated instances or their registrations.</summary>
    public async Task<bool> TryApplyAsync(PluginResolution desired, Func<PluginManifest, IPluginInstance> factory,
        IReadOnlySet<string> disabled, Action commit, Action? onStarted = null)
    {
        await _gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failedReplacement != null) return false;
            var changes = desired.LoadOrder.Where(m => !_entries.TryGetValue(m.Id, out var e) ||
                e.Manifest.Version != m.Version).ToArray();
            if (_entries.Keys.Any(id => !desired.Dependencies.ContainsKey(id)))
                return false;
            if (changes.Length == 0) { commit(); return true; }
            if (changes.Length != 1 || changes[0].UpdateMode != "hot_reload") return false;

            var manifest = changes[0];
            if (!await TryReplaceAsync(manifest, factory, !disabled.Contains(manifest.Id), commit, onStarted))
                return false;
            _resolution = desired;
            _factory = factory;
            _disabled.Clear();
            _disabled.UnionWith(disabled);
            return true;
        }
        finally { _gate.Release(); }
    }

#if DEBUG
    /// <summary>Replace one running module with a build of the same manifest. Never change the activation graph.</summary>
    public async Task<bool> TryApplyDevelopmentBuildAsync(string id, Func<IPluginInstance> create,
        Action commit, Action? onStarted = null)
    {
        await _gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failedReplacement != null || !_entries.TryGetValue(id, out var entry) ||
                entry.State != PluginState.Running || entry.Instance == null ||
                HasConsumer(id) || _entries.Values.Any(consumer =>
                    consumer.Instance != null && consumer.Manifest.Dependencies.Any(dependency =>
                        dependency.Optional && dependency.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) &&
                    !consumer.Instance.CanReloadForDevelopment)) return false;
            // A host-selected precompiled package has no Debug module contract. Its single page's
            // release callback is destructive, so call it only after all other checks have passed.
            if (!entry.Instance.TryPrepareDevelopmentReload()) return false;
            return await ReplaceAsync(entry.Manifest, _ => create(), enabled: true, commit, onStarted);
        }
        finally { _gate.Release(); }
    }
#endif

    private Task<bool> TryReplaceAsync(PluginManifest manifest, Func<PluginManifest, IPluginInstance> factory,
        bool enabled, Action? commit, Action? onStarted)
    {
        var old = _entries.GetValueOrDefault(manifest.Id);
        if (old?.State is PluginState.Failed or PluginState.RestartRequired ||
            old?.Instance != null && !CanRestart(old)) return Task.FromResult(false);
        return ReplaceAsync(manifest, factory, enabled, commit, onStarted);
    }

    private async Task<bool> ReplaceAsync(PluginManifest manifest, Func<PluginManifest, IPluginInstance> factory,
        bool enabled, Action? commit, Action? onStarted)
    {
        var id = manifest.Id;
        var old = _entries.GetValueOrDefault(id);
        var wasRunning = old?.State == PluginState.Running;
        var start = enabled && (wasRunning || manifest.Modules.Any(m => m.Load == "startup"));
        if (start && manifest.Dependencies.Any(d => !d.Optional &&
            (!_entries.TryGetValue(d.Id, out var provider) || provider.State != PluginState.Running))) return false;

        var next = new Entry(manifest) { State = enabled ? PluginState.Discovered : PluginState.Disabled };
        if (wasRunning)
        {
            try { await Stop(old!, CancellationToken.None); }
            catch (Exception error) { throw new PluginStopFailedException(id, error); }
        }
        try
        {
            if (start)
            {
                await StartInstanceAsync(next, factory, CancellationToken.None);
                onStarted?.Invoke();
            }
            commit?.Invoke();
        }
        catch (Exception failure)
        {
            // Withdraw even a partially registered candidate before the previous
            // version can claim the same IDs. Never run two owners after a failed stop.
            try
            {
                await Stop(next, CancellationToken.None);
                if (wasRunning)
                {
                    await StartInstanceAsync(old!, _factory, CancellationToken.None);
                    onStarted?.Invoke();
                }
            }
            catch (Exception recovery)
            {
                // A failed stop still owns its dependencies. Retain it for shutdown
                // without publishing an uncommitted version in the active graph.
                if (next.Instance != null) _failedReplacement = next;
                var errors = new List<Exception> { failure, recovery };
                if (old != null)
                {
                    // The old factory or page can fail after publishing registrations too.
                    try { await Stop(old, CancellationToken.None); }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                    old.State = PluginState.Failed;
                    old.Error = recovery.Message;
                }
                throw new AggregateException("Plugin replacement and recovery failed.", errors);
            }
            throw;
        }

        _entries[id] = next;
        return true;
    }

    public async Task DisableAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.ContainsKey(id)) throw new KeyNotFoundException(id);
            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
            foreach (var manifest in _resolution.LoadOrder)
                if (manifest.Dependencies.Any(d => !d.Optional && affected.Contains(d.Id))) affected.Add(manifest.Id);
            _disabled.UnionWith(affected);
            foreach (var manifest in _resolution.LoadOrder.Reverse().Where(p => affected.Contains(p.Id)))
                await Stop(_entries[manifest.Id], cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private bool HasConsumer(string id)
    {
        bool Requires(Entry e) => e.Instance != null &&
            e.Manifest.Dependencies.Any(d => !d.Optional && d.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return (_failedReplacement != null && Requires(_failedReplacement)) || _entries.Values.Any(Requires);
    }

    private static async Task Stop(Entry entry, CancellationToken token)
    {
        if (entry.Instance == null) return;
        entry.State = PluginState.Stopping;
        try
        {
            await entry.Instance.StopAsync(token);
            await entry.Instance.DisposeAsync();
            var canReload = entry.Instance.CanReload;
            entry.Instance = null;
            entry.State = entry.Manifest.UpdateMode == "hot_reload" && canReload ? PluginState.Disabled : PluginState.RestartRequired;
            entry.Error = null;
        }
        catch (Exception error)
        {
            entry.State = PluginState.Failed;
            entry.Error = error.Message;
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            var failures = new List<Exception>();
            if (_failedReplacement != null)
            {
                try { await Stop(_failedReplacement, CancellationToken.None); _failedReplacement = null; }
                catch (Exception error) { failures.Add(error); }
            }
            foreach (var manifest in _resolution.LoadOrder.Reverse())
            {
                if (HasConsumer(manifest.Id)) continue;
                try { await Stop(_entries[manifest.Id], CancellationToken.None); }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count > 0) throw new AggregateException("Plugin shutdown failed; dependencies remain owned.", failures);
            _disposed = true;
        }
        finally { _gate.Release(); }
    }
}
