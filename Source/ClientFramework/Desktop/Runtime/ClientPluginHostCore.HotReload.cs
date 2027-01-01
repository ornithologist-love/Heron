#if DEBUG
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Threading;
using Heron.ClientFramework.Plugins;

namespace Heron.ClientFramework.Runtime;

public sealed partial class ClientPluginHostCore
{
    private PluginPackage[] _developmentPackages = [];
    private DevelopmentWatch? _watch;
    /// <summary>The current page may temporarily disappear while its owner is being replaced.</summary>
    public bool IsReplacingForDevelopment { get; private set; }

    /// <summary>Observe only the source outputs explicitly selected by a desktop development build.</summary>
    public async Task WatchDevelopmentBuildsAsync(IEnumerable<string> outputs, Func<string, Action?> capture,
        Func<string, bool>? canReplace = null, IReadOnlyCollection<string>? pagePackages = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!Started || _watch != null || !MetadataUpdater.IsSupported) return;
        var watch = new DevelopmentWatch(this, capture, canReplace, pagePackages);
        _watch = watch;
        await watch.StartAsync(outputs);
    }

    public async Task StopWatchingDevelopmentBuildsAsync()
    {
        if (_watch == null) return;
        await _watch.StopAsync();
        _watch = null;
    }

    private sealed class DevelopmentWatch(ClientPluginHostCore host, Func<string, Action?> capture,
        Func<string, bool>? canReplace, IReadOnlyCollection<string>? pagePackages)
    {
        private sealed class Target(PluginPackage package, string output, string marker, Guid build, Guid mvid,
            Dictionary<string, string> dependencies, bool pagePackage)
        {
            public PluginPackage Package { get; } = package;
            public string Id => Package.Manifest.Id;
            public string Output { get; } = output;
            public string Marker { get; } = marker;
            public bool PagePackage { get; } = pagePackage;
            public Guid LastBuild = build;
            public HashSet<Guid> Seen { get; } = [mvid];
            public Dictionary<string, string> Dependencies { get; } = dependencies;
            public string? Active;
            public Candidate? Pending;
            public bool Deferred;
        }

        private sealed record Candidate(Guid Build, Guid Mvid, string File)
        {
            public ClientPluginInstance? Instance { get; set; }
        }
        private sealed record Retired(Target Target, WeakReference Context, string File, long Time);

        private readonly Dictionary<string, Target> _targets = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Retired> _retired = [];
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(450) };
        private Task? _switch;
        private bool _stopping;
        private readonly bool _checkUnload = Environment.GetEnvironmentVariable("HeronCheckUnload") == "1";
        private long _nextGC;
        private long _lastRetirement;
        private Task? _gc;

        private void Log(string text) => host.Log($"Plugin L2 {text}");

        public async Task StartAsync(IEnumerable<string> outputs)
        {
            foreach (var output in outputs)
            {
                try
                {
                    var target = await Task.Run(() => Inspect(output));
                    if (_stopping) return;
                    _targets.Add(target.Id, target);
                    Log($"watching {target.Id} mvid={target.Seen.Single()} pid={Environment.ProcessId}");
                }
                catch (Exception e) { Log($"unavailable {output}: {e.Message}"); }
            }

            if (_targets.Count == 0 || _stopping) return;
            _timer.Tick += Tick;
            _timer.Start();
        }

        public async Task StopAsync()
        {
            _stopping = true;
            _timer.Stop();
            _timer.Tick -= Tick;
            if (_switch != null) await _switch;
            foreach (var target in _targets.Values)
                if (target.Pending is { } pending) Delete(target, pending.File);
        }

        public string? ActiveFile(PluginPackage package) =>
            _targets.TryGetValue(package.Manifest.Id, out var target) && target.Package.Directory == package.Directory
                ? target.Active : null;

        public bool IsPagePackage(PluginPackage package) =>
            _targets.TryGetValue(package.Manifest.Id, out var target) && target.PagePackage &&
            target.Package.Directory == package.Directory;

        private static Guid ModuleId(string path)
        {
            using var pe = new PEReader(File.OpenRead(path));
            var reader = pe.GetMetadataReader();
            return reader.GetGuid(reader.GetModuleDefinition().Mvid);
        }

        private static void CheckManifest(PluginPackage package, string output)
        {
            if (!JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(package.ResolveFile("plugin.json"))),
                    JsonNode.Parse(File.ReadAllText(Path.Combine(output, "plugin.json")))))
                throw new InvalidDataException("Plugin manifest changed. Restart watch.");
        }

        private static string Fingerprint(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        private Target Inspect(string output)
        {
            var source = PluginPackage.Read(Path.Combine(output, "plugin.json"));
            var package = host._developmentPackages.Single(p => p.Manifest.Id == source.Manifest.Id);
            CheckManifest(package, output);
            if (package.Manifest.Modules is not [{ Load: "startup" } module])
                throw new InvalidDataException("A watched package must have one startup module.");
            var pagePackage = pagePackages?.Contains(package.Manifest.Id, StringComparer.OrdinalIgnoreCase) == true;
            var marker = Path.TrimEndingDirectorySeparator(output) + ".ready";
            var build = Guid.Parse(File.ReadAllText(marker));
            var mvid = ModuleId(package.ResolveFile(module.Assembly));
            if (ModuleId(source.ResolveFile(module.Assembly)) != mvid)
                throw new InvalidDataException("Plugin changed during startup. Restart watch.");

            // Watch the private binaries and assets that were actually included by host assembly filtering.
            var dependencies = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(output, file))
                .Where(file => file != module.Assembly && file != "plugin.json" &&
                    !file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) && File.Exists(package.ResolveFile(file)))
                .ToDictionary(file => file, file => Fingerprint(source.ResolveFile(file)));
            if (pagePackage && (Path.GetFileName(module.Assembly) != module.Assembly ||
                dependencies.Keys.Any(file => Path.GetFileName(file) != file)))
                throw new InvalidDataException("Only flat, single-page packages support development package replacement.");
            return new Target(package, output, marker, build, mvid, dependencies, pagePackage);
        }

        private void Tick(object? sender, EventArgs args)
        {
            if (_switch is { IsCompleted: false } || _stopping) return;
            CheckRetired();
            _switch = PollAsync();
        }

        private async Task PollAsync()
        {
            foreach (var target in _targets.Values)
            {
                if (_stopping) return;
                try
                {
                    var build = ReadBuild(target);
                    if (build == null) continue;
                    if (build != target.LastBuild)
                    {
                        if (target.Pending is { } stale) Delete(target, stale.File);
                        target.Pending = null;
                        target.Deferred = false;
                        target.LastBuild = build.Value;
                        var candidate = await Task.Run(() => StageAsync(target, build.Value));
                        if (candidate == null) continue;
                        if (_stopping || ReadBuild(target) != build)
                        {
                            Delete(target, candidate.File);
                            continue;
                        }
                        target.Pending = candidate;
                    }

                    if (target.Pending is not { } pending) continue;
                    if (_retired.Count(r => r.Target == target) >= 8 || !await TrySwitchAsync(target, pending))
                    {
                        if (!target.Deferred) Log($"deferred {target.Id} until idle, enabled and safe to unload");
                        target.Deferred = true;
                        continue;
                    }
                    target.Pending = null;
                    Log($"applied {target.Id} pid={Environment.ProcessId} mvid={pending.Mvid}");
                }
                catch (Exception e)
                {
                    // Startup or page restoration failed. The lifecycle owns rollback and failed-stop recovery.
                    if (target.Pending is { } pending && pending.Instance?.UnloadReference == null &&
                        !_retired.Any(r => r.Target == target && r.File == pending.File))
                        Delete(target, pending.File);
                    target.Pending = null;
                    Log($"failed {target.Id}: {e}");
                }
            }
        }

        private static Guid? ReadBuild(Target target)
        {
            try { return Guid.TryParse(File.ReadAllText(target.Marker), out var build) ? build : null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private async Task<Candidate?> StageAsync(Target target, Guid build)
        {
            for (var attempt = 0; ReadBuild(target) == build; attempt++)
            {
                try { return Stage(target, build); }
                catch (IOException) when (attempt < 3)
                {
                    // A second build may already be replacing the PDB or a private dependency.
                    await Task.Delay(100);
                }
            }
            return null;
        }

        private Candidate? Stage(Target target, Guid build)
        {
            CheckManifest(target.Package, target.Output);
            if (target.PagePackage) return StagePagePackage(target, build);
            if (target.Dependencies.Any(pair => Fingerprint(Path.Combine(target.Output, pair.Key)) != pair.Value))
                throw new InvalidDataException("Plugin dependencies changed. Restart watch.");

            var module = target.Package.Manifest.Modules.Single().Assembly;
            var source = Path.Combine(target.Output, module);
            var original = target.Package.ResolveFile(module);
            if (AssemblyName.GetAssemblyName(source).FullName != AssemblyName.GetAssemblyName(original).FullName)
                throw new InvalidDataException("Plugin assembly identity changed. Restart watch.");
            var id = ModuleId(source);
            if (target.Seen.Contains(id)) return null;

            // Keep Assembly.Location next to native tools and private runtime assets. The SDK may rebuild
            // the same output path immediately, so never lock a compiler output or overwrite a live DLL.
            var file = Path.ChangeExtension(module, $"hmr-{Guid.NewGuid():N}.dll");
            var destination = target.Package.ResolveFile(file);
            try
            {
                File.Copy(source, destination);
                if (File.Exists(Path.ChangeExtension(source, ".pdb")))
                    File.Copy(Path.ChangeExtension(source, ".pdb"), Path.ChangeExtension(destination, ".pdb"));
                if (ModuleId(destination) != id) throw new IOException("Plugin changed during staging.");
                return new Candidate(build, id, file);
            }
            catch
            {
                Delete(target, file);
                throw;
            }
        }

        // A precompiled page may live in a private managed dependency. Give it its own resolver
        // and keep native binaries beside that dependency, even if the entry MVID did not change.
        private Candidate StagePagePackage(Target target, Guid build)
        {
            var module = target.Package.Manifest.Modules.Single().Assembly;
            var folder = $".hmr-{Guid.NewGuid():N}";
            var file = Path.Combine(folder, module);
            var directory = target.Package.ResolveFile(folder);
            Directory.CreateDirectory(directory);
            try
            {
                // Only files from the assembled package may be staged. Metadata, native libraries
                // and assets stay pinned. Managed replacements must keep their assembly identity.
                foreach (var name in target.Dependencies.Keys.Append(module).Append("plugin.json"))
                {
                    var copy = Path.Combine(directory, name);
                    var source = Path.Combine(target.Output, name);
                    if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException("Plugin source links are not supported.");
                    File.Copy(source, copy);
                    if (name == "plugin.json") continue;
                    if (name != module && Fingerprint(copy) == target.Dependencies[name]) continue;
                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        AssemblyName.GetAssemblyName(copy).FullName != AssemblyName.GetAssemblyName(target.Package.ResolveFile(name)).FullName)
                        throw new InvalidDataException($"Package asset or assembly identity changed: {name}. Restart watch.");
                }
                CheckManifest(target.Package, directory);
                return new Candidate(build, ModuleId(target.Package.ResolveFile(file)), file);
            }
            catch
            {
                Delete(target, file);
                throw;
            }
        }

        private async Task<bool> TrySwitchAsync(Target target, Candidate candidate)
        {
            await host._preferenceGate.WaitAsync();
            try
            {
                var id = target.Id;
                if (_stopping || host._disabled.Contains(id) || canReplace?.Invoke(id) == false ||
                    ReadBuild(target) != candidate.Build) return false;
                using var tools = host._registry.TryReserveToolReload(id);
                if (tools == null) return false;
                var restore = capture(id);
                restore += host._registry.CapturePageState(id);
                using var update = host.BeginHostUpdate();
                IPluginInstance Create()
                {
                    var instance = (ClientPluginInstance)host._createInstance!(target.Package);
                    candidate.Instance = instance;
                    instance.DevelopmentModuleFile = candidate.File;
                    target.Seen.Add(candidate.Mvid);
                    return instance;
                }
                host.IsReplacingForDevelopment = true;
                try
                {
                    return await host._runtime!.TryApplyDevelopmentBuildAsync(id, Create,
                        () => target.Active = candidate.File, restore);
                }
                finally { host.IsReplacingForDevelopment = false; }
            }
            finally { host._preferenceGate.Release(); }
        }

        public void Retire(PluginPackage package, Assembly assembly, WeakReference context)
        {
            if (_stopping || !_targets.TryGetValue(package.Manifest.Id, out var target) ||
                target.Package.Directory != package.Directory) return;
            var now = Environment.TickCount64;
            _retired.Add(new(target, context, Path.GetRelativePath(package.Directory, assembly.Location), now));
            _nextGC = now + 1000;
            _lastRetirement = now;
            // Resolve the old control types while its private dependencies can still be loaded.
            static Type[] TypesOf(Assembly owner)
            {
                try { return owner.GetTypes(); }
                catch (ReflectionTypeLoadException error) { return error.Types.OfType<Type>().ToArray(); }
            }
            var types = target.PagePackage && System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly) is { } load
                ? load.Assemblies.SelectMany(TypesOf).ToArray() : TypesOf(assembly);
            // Detach, layout and focus changes may still repopulate property caches until this UI turn ends.
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    // A rebuild bypasses the SDK's metadata update handlers. Invoke the JSON handler
                    // to release cached type metadata, including anonymous schemas of desktop tools.
                    foreach (var handler in typeof(System.Text.Json.JsonSerializer).Assembly
                                 .GetCustomAttributes<MetadataUpdateHandlerAttribute>())
                        handler.HandlerType.GetMethod("ClearCache", [typeof(Type[])])?.Invoke(null, [types]);
                    var controls = types.Where(t => typeof(AvaloniaObject).IsAssignableFrom(t)).ToArray();
                    if (controls.Length > 0 && !AvaloniaPropertyRegistry.Instance.UnregisterByModule(controls))
                        Log($"property cleanup failed {target.Id}");
                }
                catch (Exception e) { Log($"property cleanup failed {target.Id}: {e.Message}"); }
            }, DispatcherPriority.ApplicationIdle);
        }

        private void CheckRetired()
        {
            var now = Environment.TickCount64;
            for (var i = _retired.Count - 1; i >= 0; i--)
            {
                var item = _retired[i];
                if (item.Context.IsAlive) continue;
                _retired.RemoveAt(i);
                if (item.Target.Active != item.File && !_retired.Any(r => r.Target == item.Target && r.File == item.File))
                    Delete(item.Target, item.File);
                Log($"previous ALC collected {item.Target.Id} after {now - item.Time} ms");
            }

            if (_retired.Count == 0 || _gc is { IsCompleted: false } || now < _nextGC) return;
            var blocked = _retired.GroupBy(r => r.Target).Any(group => group.Key.Pending != null && group.Count() >= 8);
            var diagnostic = _checkUnload && now - _retired[^1].Time <= 300_000;
            // A quiet desktop can go hours without a full GC. A finalizer or a delayed
            // render may keep a generation alive through the first collection.
            var idle = now - _lastRetirement is >= 60_000 and < 240_000;
            if (!blocked && !diagnostic && !idle) return;
            _nextGC = now + (diagnostic ? 15_000 : 60_000);
            _gc = Task.Run(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            });
        }

        private void Delete(Target target, string file) => _ = DeleteAsync(target, file);

        private async Task DeleteAsync(Target target, string file)
        {
            // Windows can keep an image mapped after the ALC weak reference dies.
            // Each staged path is unique and never reused by subsequent builds.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    DeleteFiles(target, file);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= 8)
                    {
                        Log($"cleanup {target.Id}: {e.Message}");
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt)).ConfigureAwait(false);
                }
            }
        }

        private static void DeleteFiles(Target target, string file)
        {
            var module = target.Package.Manifest.Modules.Single().Assembly;
            if (target.PagePackage)
            {
                var folder = Path.GetDirectoryName(file);
                if (folder == null || !folder.StartsWith(".hmr-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(folder[5..], "N", out _) || Path.GetFileName(file) != module) return;
                var directory = target.Package.ResolveFile(folder);
                if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
                foreach (var name in target.Dependencies.Keys.Append(module).Append("plugin.json"))
                    File.Delete(Path.Combine(directory, name));
                Directory.Delete(directory);
                return;
            }
            var prefix = Path.ChangeExtension(module, "hmr-");
            if (!file.StartsWith(prefix, StringComparison.Ordinal) || !file.EndsWith(".dll", StringComparison.Ordinal) ||
                !Guid.TryParseExact(file[prefix.Length..^4], "N", out _)) return;
            var path = target.Package.ResolveFile(file);
            File.Delete(path);
            File.Delete(Path.ChangeExtension(path, ".pdb"));
        }
    }
}
#endif
