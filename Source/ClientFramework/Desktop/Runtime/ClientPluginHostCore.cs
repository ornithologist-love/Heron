using System.Text.Json;
using Heron.ClientFramework.Plugins;

namespace Heron.ClientFramework.Runtime;

/// <summary>User-facing messages of the plugin host. The embedding product supplies its own language and copy.</summary>
public sealed record ClientPluginHostText
{
    public string NotAssembled { get; init; } = "Plugin packages are not assembled.";
    public string InvalidEmptyPlatformEdition { get; init; } = "The empty platform edition contains unfiltered plugins or lacks its platform marker.";
    public string RecoveredPrefix { get; init; } = "Restored the plugins bundled with the client: ";
    public string StartupErrorPending { get; init; } = "Resolve the current plugin startup error first.";
    public string FeaturesNotInitialized { get; init; } = "Features are not initialized yet.";
    public string PluginsNotInitialized { get; init; } = "Plugins are not initialized yet.";
    public string LocalPluginsUnavailable { get; init; } = "Local plugin import is unavailable.";
    public string BundledPluginIdPrefix { get; init; } = "This plugin ID is reserved by the bundled plugins: ";
    public string LocalRecoveryPrefix { get; init; } = "Recovered the local plugin selection: ";
    public string LocalTrialFailed { get; init; } = "The local plugin trial did not complete. The previous selection was restored.";
}

public sealed record ClientPluginHostOptions
{
    /// <summary>Directory holding one <c>&lt;id&gt;</c> directory per built-in plugin, <c>edition.json</c> and <c>host-api.json</c>.</summary>
    public required string BaseDirectory { get; init; }
#if DEBUG
    /// <summary>Use a temporary edition for development while resolving shared contracts from the host.</summary>
    public string? DevelopmentEditionDirectory { get; init; }
#endif

    /// <summary>Per-user root for installed versions and enablement choices, one subdirectory per edition.</summary>
    public required string PluginsRoot { get; init; }

    /// <summary>Carry explicit user choices from previous plugin IDs to their replacements.</summary>
    public IReadOnlyDictionary<string, string>? RenamedPluginIds { get; init; }

    /// <summary>Host assembly whose shared contracts plugins bind to.</summary>
    public string? HostAssemblyPath { get; init; }
    public IReadOnlySet<string>? DeferredSharedAssemblies { get; init; }

    /// <summary>
    ///     When set, the host consumes only the bundled packages filtered for this platform: no user-installed
    ///     overrides, no trial bookkeeping, and an empty edition must be marked for this platform and ship no plugins.
    /// </summary>
    public string? BundledOnlyPlatform { get; init; }

    /// <summary>Allows explicitly imported plugins to supplement the shipped edition using a separate activation journal.</summary>
    public bool AllowLocalPlugins { get; init; }

    /// <summary>
    ///     Evaluated after the edition is read. When true the plugin set follows the shipped edition across host
    ///     upgrades: plugins outside it are ignored and pinned versions older than the bundled ones are raised.
    /// </summary>
    public Func<bool> FollowShippedEdition { get; init; } = static () => false;

    public ClientPluginHostText Text { get; init; } = new();
    public Action<string> Log { get; init; } = static _ => { };
}

/// <summary>Packages and resolution chosen at startup, plus the recovery note when an override was rejected.</summary>
public sealed record ClientPluginStartupSelection(PluginPackage[] Packages, PluginResolution Resolution, string? RecoveryMessage);

/// <summary>
///     Product-neutral plugin host: reads the bundled packages and edition, applies the host interface, version
///     locks, rollback and enablement choices, starts plugins in dependency order and stages updates.
///     Product capabilities reach plugins through the services factory; the host does not know their types.
/// </summary>
public sealed partial class ClientPluginHostCore : IAsyncDisposable
{
    private readonly ClientPluginHostOptions _options;
    private readonly ClientPluginRegistry _registry;
    private readonly Func<PluginManifest, IReadOnlyDictionary<Type, object>> _services;
    private readonly SemaphoreSlim _preferenceGate = new(1);
    private PluginLifecycle? _runtime;
    private PluginEnablementStore? _preferences;
    private PluginResolution? _resolution;
    private PluginVersionStore _store;
    private PluginVersionStore? _localStore;
    private ClientLocalPlugins? _localPlugins;
    private Func<PluginPackage, IPluginInstance>? _createInstance;
    private HashSet<string> _disabledByDefault = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);

    public ClientPluginHostCore(ClientPluginHostOptions options, ClientPluginRegistry registry,
        Func<PluginManifest, IReadOnlyDictionary<Type, object>> services)
    {
        _options = options;
        _registry = registry;
        _services = services;
        _store = new PluginVersionStore(Path.Combine(options.PluginsRoot, "full"));
    }

    /// <summary>The edition read at startup; null until the bundled packages were found.</summary>
    public PluginEdition? Edition { get; private set; }
    public string HostAPI { get; private set; } = "";
    public string? Error { get; private set; }
    public string? RecoveryMessage { get; private set; }

    /// <summary>True once plugins were activated and startup finished without an unhandled error.</summary>
    public bool Started { get; private set; }
    public bool IsActivated => _runtime != null;
    private PluginVersionStore ActivationStore => _localStore ?? _store;
    public bool HasPendingUpdate => ActivationStore.ReadState().Pending != null;
    public IReadOnlyList<PluginLockEntry> PendingLocalPlugins => _localStore?.ReadState().Pending ?? [];

    public IReadOnlyList<PluginStatus> Status => _runtime?.GetStatus().Select(s =>
    {
        var metadata = Edition?.PluginMetadata.GetValueOrDefault(s.Id);
        return s with
        {
            EnabledNextStart = !_disabled.Contains(s.Id),
            DisplayName = metadata?.Title ?? s.DisplayName,
            Description = metadata?.Description ?? "",
            EnabledByDefault = metadata?.EnabledByDefault ?? true,
        };
    }).ToArray() ?? [];

    public IReadOnlyList<StartupTimingEntry> PluginTimings { get; private set; } = [];

    public Task InitializeAsync() => InitializeAsync(null);

    public async Task InitializeAsync(IStartupProgress? progress)
    {
        if (_runtime != null) return;
        try { await InitializeCoreAsync(progress); }
        catch (Exception error) { Error = error.Message; Log("startup failed: " + error); }
    }

    private async Task InitializeCoreAsync(IStartupProgress? progress)
    {
        var discoverSw = System.Diagnostics.Stopwatch.StartNew();
        await progress.ReportAndYieldAsync("正在解析插件清单与版本策略…", 0.14);
        var packageRoot = _options.BaseDirectory;
#if DEBUG
        packageRoot = _options.DevelopmentEditionDirectory ?? packageRoot;
#endif
        var builtin = PluginPackage.BuiltinDirectories(packageRoot)
            .Select(d => PluginPackage.Read(Path.Combine(d, "plugin.json"))).ToArray();
        var editionPath = Path.Combine(packageRoot, "edition.json");
        if (builtin.Length == 0 && !File.Exists(editionPath))
            throw new InvalidDataException(_options.Text.NotAssembled);
        var edition = File.Exists(editionPath)
            ? PluginEdition.Read(editionPath)
            : new PluginEdition("full", builtin.Select(p => p.Manifest.Id).ToArray());
        if (_options.BundledOnlyPlatform is { } platform && edition.Plugins.Length == 0)
        {
            if (edition.TargetPlatform != platform || builtin.Length != 0)
                throw new PlatformNotSupportedException(_options.Text.InvalidEmptyPlatformEdition);
            if (!_options.AllowLocalPlugins)
            {
                Edition = edition;
                Log($"startup edition={edition.Name} plugins=[] base={_options.BaseDirectory}");
                return; // Do not activate user-installed packages from an earlier edition state.
            }
        }

        Edition = edition;
        _store = new PluginVersionStore(Path.Combine(_options.PluginsRoot, edition.Name));
        var policy = PluginHostPolicy.Read(Path.Combine(_options.BaseDirectory, "host-api.json"));
        HostAPI = policy.HostAPI;
        var bundledPlatform = _options.AllowLocalPlugins
            ? _options.BundledOnlyPlatform ?? edition.TargetPlatform ?? PluginEdition.CurrentPlatform
            : _options.BundledOnlyPlatform;
        var selection = SelectStartup(builtin, edition, _store, policy.HostAPI, bundledPlatform,
            !_options.AllowLocalPlugins && _options.FollowShippedEdition(), _options.Text);
        if (_options.AllowLocalPlugins)
        {
            _localStore = new PluginVersionStore(Path.Combine(_options.PluginsRoot, edition.Name, "local"));
            _localPlugins = new ClientLocalPlugins(_localStore, selection, builtin.Select(package => package.Manifest.Id), policy.HostAPI, _options.Text);
            selection = _localPlugins.SelectStartup();
        }
        var packages = selection.Packages;
#if DEBUG
        _developmentPackages = packages.Where(p => builtin.Any(b => b.Directory == p.Directory)).ToArray();
#endif
        var resolution = selection.Resolution;
        RecoveryMessage = selection.RecoveryMessage;
        _resolution = resolution;
        _disabledByDefault = edition.PluginMetadata.Where(pair => !pair.Value.EnabledByDefault)
            .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _preferences = new PluginEnablementStore(Path.Combine(_options.PluginsRoot, edition.Name, "disabled.json"))
        {
            RenamedPluginIds = _options.RenamedPluginIds
        };
        _disabled = PluginEnablementStore.Blocked(resolution, _preferences.Read(_disabledByDefault));
        _registry.SetHiddenOwners(_disabled);
        Log($"startup edition={edition.Name} disabled=[{string.Join(",", _disabled)}] base={_options.BaseDirectory}");
        discoverSw.Stop();
        progress?.RecordTiming(new StartupTimingEntry("stage", "plugin-resolve", "解析插件清单", discoverSw.ElapsedMilliseconds));

        await progress.ReportAndYieldAsync("正在加载共享运行时程序集…", 0.22);
        var sharedSw = System.Diagnostics.Stopwatch.StartNew();
        var deferred = new Dictionary<string, Lazy<System.Reflection.Assembly>>(StringComparer.OrdinalIgnoreCase);
#if DEBUG
        var shared = policy.LoadSharedAssemblies(_options.BaseDirectory, _options.HostAssemblyPath, Log, _options.DeferredSharedAssemblies, deferred);
#else
        var shared = policy.LoadSharedAssemblies(_options.BaseDirectory, _options.HostAssemblyPath, null, _options.DeferredSharedAssemblies, deferred);
#endif
        sharedSw.Stop();
        progress?.RecordTiming(new StartupTimingEntry("stage", "shared-assemblies", "加载共享程序集", sharedSw.ElapsedMilliseconds));

        _createInstance = package => new ClientPluginInstance(package, shared, _registry,
            _services(package.Manifest), Log, policy.CompatiblePatchPrefixes, policy.CompatibleAssemblyVersions)
            {
                DeferredShared = deferred,
#if DEBUG
                DevelopmentModuleFile = _watch?.ActiveFile(package),
                IsDevelopmentPagePackage = () => _watch?.IsPagePackage(package) == true,
                Retiring = (assembly, context) => _watch?.Retire(package, assembly, context),
#endif
            };
        _runtime = new PluginLifecycle(resolution, FactoryFor(packages), _disabled);

        var startupPlugins = resolution.LoadOrder
            .Where(m => !_disabled.Contains(m.Id) && m.Modules.Any(module => module.Load == "startup"))
            .ToArray();
        var timings = new List<StartupTimingEntry>(startupPlugins.Length);
        for (var i = 0; i < startupPlugins.Length; i++)
        {
            var manifest = startupPlugins[i];
            var displayName = edition.PluginMetadata.GetValueOrDefault(manifest.Id)?.Title
                ?? (string.IsNullOrWhiteSpace(manifest.DisplayName) ? manifest.Id : manifest.DisplayName);
            var ratio = startupPlugins.Length == 0 ? 0.80 : 0.26 + 0.54 * i / startupPlugins.Length;
            await progress.ReportAndYieldAsync(
                $"正在加载插件：{displayName}",
                ratio,
                $"{manifest.Id} · {i + 1}/{startupPlugins.Length}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await _runtime.EnableAsync(manifest.Id);
                sw.Stop();
                var entry = new StartupTimingEntry("plugin", manifest.Id, displayName, sw.ElapsedMilliseconds, Succeeded: true);
                timings.Add(entry);
                progress?.RecordTiming(entry);
                Log($"started {manifest.Id} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception error)
            {
                sw.Stop();
                Error = error.Message;
                var entry = new StartupTimingEntry("plugin", manifest.Id, displayName, sw.ElapsedMilliseconds, Succeeded: false, error.Message);
                timings.Add(entry);
                progress?.RecordTiming(entry);
                Log($"start failed {manifest.Id} ({sw.ElapsedMilliseconds} ms): {error}");
            }
        }
        PluginTimings = timings;
        if (timings.Count > 0)
        {
            var ordered = string.Join(", ", timings.OrderByDescending(t => t.ElapsedMs)
                .Select(t => t.Succeeded ? $"{t.Id}={t.ElapsedMs}ms" : $"{t.Id}={t.ElapsedMs}ms(failed)"));
            Log($"startup plugin timings: total={timings.Sum(t => t.ElapsedMs)}ms [{ordered}]");
        }
        if (Error == null)
        {
            if (_localPlugins?.HasTrial == true) ActivationStore.MarkHealthy();
            if (_localPlugins == null && _options.BundledOnlyPlatform == null) _store.MarkHealthy();
        }
        Started = true;
        // A failed trial remains marked booting; the next process recovers the previous healthy group.
    }

    /// <summary>
    ///     Chooses the packages to start: the healthy or trial version group when one exists, otherwise the bundled
    ///     packages. An override that cannot be resolved resets the store to the bundled packages and is reported.
    /// </summary>
    public static ClientPluginStartupSelection SelectStartup(IReadOnlyList<PluginPackage> bundled, PluginEdition edition,
        PluginVersionStore store, string hostAPI, string? bundledOnlyPlatform, bool followShippedEdition,
        ClientPluginHostText? text = null)
    {
        text ??= new();
        var builtin = bundled.ToArray();
        var editionPluginIds = followShippedEdition
            ? edition.Resolve(builtin.Select(p => p.Manifest), hostAPI).LoadOrder
                .Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        if (editionPluginIds != null)
            builtin = builtin.Where(p => editionPluginIds.Contains(p.Manifest.Id)).ToArray();
        try
        {
            if (bundledOnlyPlatform != null)
                return new(builtin, edition.ForPlatform(bundledOnlyPlatform).Resolve(builtin.Select(p => p.Manifest), hostAPI), null);

            var pinned = store.BeginStartup();
            if (editionPluginIds != null)
            {
                var bundledVersions = builtin.ToDictionary(p => p.Manifest.Id, p => p.Manifest.Version,
                    StringComparer.OrdinalIgnoreCase);
                pinned = pinned.Where(p => editionPluginIds.Contains(p.Id)).Select(p =>
                    PluginVersion.Parse(p.Version).CompareTo(PluginVersion.Parse(bundledVersions[p.Id])) < 0
                        ? new PluginLockEntry(p.Id, bundledVersions[p.Id])
                        : p).ToArray();
            }
            var state = store.ReadState();
            var available = store.InstalledPackages().Concat(builtin)
                .Where(p => editionPluginIds == null || editionPluginIds.Contains(p.Manifest.Id))
                .GroupBy(p => (p.Manifest.Id, p.Manifest.Version)).Select(g => g.First()).ToArray();
            var packages = state.HasActive || state.Booting ? PluginVersionStore.Select(pinned, available) : builtin;
            var roots = state.HasActive || state.Booting ? pinned.Select(p => p.Id) : edition.Plugins;
            return new(packages, PluginDependencyGraph.Resolve(packages.Select(p => p.Manifest), roots, hostAPI), null);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or JsonException
            or ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            // An incompatible override must not prevent the newly installed host from opening.
            var resolution = edition.Resolve(builtin.Select(p => p.Manifest), hostAPI);
            store.ResetToBuiltin();
            return new(builtin, resolution, text.RecoveredPrefix + error.Message);
        }
    }

    public IDisposable BeginHostUpdate() => ActivationStore.AcquireUpdateLock();

    private Func<PluginManifest, IPluginInstance> FactoryFor(IEnumerable<PluginPackage> packages)
    {
        var selected = packages.ToDictionary(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase);
        return manifest => _createInstance!(selected[manifest.Id]);
    }

    /// <summary>Validate and install one trusted ZIP. Only an eligible local package switches immediately.</summary>
    public async Task<PluginManifest> ImportLocalPluginAsync(string archivePath, Action? restorePage = null)
    {
        await _preferenceGate.WaitAsync();
        try
        {
            var local = RequireLocalPlugins();
            var manifest = await local.ImportAsync(archivePath);
            if (manifest.UpdateMode == "hot_reload")
                await ApplyPendingCoreAsync(local, restorePage);
            return manifest;
        }
        finally { _preferenceGate.Release(); }
    }

    /// <summary>Restart the active package in process, leaving version pins and preferences untouched.</summary>
    public async Task<bool> TryRestartPluginAsync(string id, Action? restorePage = null)
    {
        await _preferenceGate.WaitAsync();
        try
        {
            if (!Started || _runtime == null || _disabled.Contains(id)) return false;
            using var update = BeginHostUpdate();
            return await _runtime.TryRestartAsync(id, restorePage);
        }
        finally { _preferenceGate.Release(); }
    }

    /// <summary>Apply an already staged local ZIP, including packages installed by a CLI.</summary>
    public async Task<bool> TryApplyPendingLocalPluginAsync(Action? restorePage = null)
    {
        await _preferenceGate.WaitAsync();
        try { return await ApplyPendingCoreAsync(RequireLocalPlugins(), restorePage); }
        finally { _preferenceGate.Release(); }
    }

    private ClientLocalPlugins RequireLocalPlugins()
    {
        if (!_options.AllowLocalPlugins) throw new InvalidOperationException(_options.Text.LocalPluginsUnavailable);
        if (Error != null) throw new InvalidOperationException(_options.Text.StartupErrorPending);
        if (!Started || _localPlugins == null || _runtime == null) throw new InvalidOperationException(_options.Text.PluginsNotInitialized);
        return _localPlugins;
    }

    private Task<bool> ApplyPendingCoreAsync(ClientLocalPlugins local, Action? restorePage) =>
        ActivationStore.TryActivatePendingAsync(async (pins, commit) =>
        {
            // Resolve again against this process's bundled set, never a directory scan.
            var next = local.ResolveTrial(pins);
            var disabled = PluginEnablementStore.Blocked(next.Resolution, _preferences!.Read(_disabledByDefault));
            if (!await _runtime!.TryApplyAsync(next.Resolution, FactoryFor(next.Packages), disabled, commit, restorePage))
                return false;
            _resolution = next.Resolution;
            _disabled = disabled;
            _registry.SetHiddenOwners(disabled);
            Log($"local activation [{string.Join(", ", pins.Select(p => p.Id + "@" + p.Version))}]");
            return true;
        });

    public void CancelPendingUpdate() => ActivationStore.RejectPending();
    public void RestoreBundledPlugins() => ActivationStore.ResetToBuiltin();

    public async Task SetEnabledNextStartAsync(string id, bool enabled)
    {
        await _preferenceGate.WaitAsync();
        try
        {
            if (_resolution == null || _preferences == null) throw new InvalidOperationException(_options.Text.FeaturesNotInitialized);
            var required = PluginEnablementStore.RequiredClosure(_resolution, id);
            var changed = enabled ? required : PluginEnablementStore.Blocked(_resolution, [id]);
            _disabled = _preferences.SetEnabled(_resolution, _disabledByDefault, changed, enabled);
            Log($"feature preference {id} enabled={enabled}; restart required; disabled=[{string.Join(",", _disabled)}]");
        }
        finally { _preferenceGate.Release(); }
    }

    /// <summary>Hides a plugin's entries; its instance and background work keep running.</summary>
    public async Task DisableAsync(string id)
    {
        await _preferenceGate.WaitAsync();
        try
        {
            if (_runtime == null || _resolution == null || _preferences == null) throw new InvalidOperationException(_options.Text.PluginsNotInitialized);
            _ = PluginEnablementStore.RequiredClosure(_resolution, id); // Validate identity before persisting.
            var changed = PluginEnablementStore.Blocked(_resolution, [id]);
            _disabled = _preferences.SetEnabled(_resolution, _disabledByDefault, changed, false);
            _registry.SetHiddenOwners(_disabled);
            Log($"feature hidden {id}; instances and background work retained; disabled=[{string.Join(",", _disabled)}]");
        }
        catch (Exception error) { Log("disable failed " + id + ": " + error); throw; }
        finally { _preferenceGate.Release(); }
    }

    public async Task EnableAsync(string id)
    {
        await _preferenceGate.WaitAsync();
        try
        {
            if (_runtime == null || _resolution == null || _preferences == null) throw new InvalidOperationException(_options.Text.PluginsNotInitialized);
            var required = PluginEnablementStore.RequiredClosure(_resolution, id);
            var needsRestart = _runtime.GetStatus().Any(s => required.Contains(s.Id) && s.State == PluginState.RestartRequired);
            if (!needsRestart) await _runtime.EnableAsync(id);
            _disabled = _preferences.SetEnabled(_resolution, _disabledByDefault, required, true);
            _registry.SetHiddenOwners(_disabled);
            Log($"enable {id}; restart_required={needsRestart}; saved disabled=[{string.Join(",", _disabled)}]");
        }
        catch (Exception error) { Log("enable failed " + id + ": " + error); throw; }
        finally { _preferenceGate.Release(); }
    }

    /// <summary>Stops plugins in reverse dependency order. Product work that calls into plugins must stop first.</summary>
    public async ValueTask DisposeAsync()
    {
#if DEBUG
        await StopWatchingDevelopmentBuildsAsync();
#endif
        if (_runtime == null) return;
        Log("shutdown begin");
        try
        {
            await _runtime.DisposeAsync();
            Log("shutdown end");
        }
        catch (Exception error)
        {
            Log("shutdown failed: " + error);
            throw;
        }
    }

    private void Log(string text) => _options.Log(text);
}
