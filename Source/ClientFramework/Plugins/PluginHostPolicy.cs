using System.Text.Json;
using System.Reflection;
using System.Runtime.Loader;

namespace Heron.ClientFramework.Plugins;

public sealed record PluginHostPolicy(
    string HostAPI,
    string[] SharedAssemblies,
    string[] SharedPrefixes,
    string[]? CompatiblePatchPrefixes = null,
    Dictionary<string, string>? CompatibleAssemblyVersions = null)
{
    public string[]? SharedNativeLibraries { get; init; }

    public static PluginHostPolicy Read(string path)
    {
        var policy = JsonSerializer.Deserialize<PluginHostPolicy>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })
            ?? throw new InvalidDataException("Host plugin policy is null.");
        PluginHostAPIVersion.Parse(policy.HostAPI);
        return policy;
    }
    public Assembly[] LoadSharedAssemblies(string directory) => LoadSharedAssemblies(directory, null);

    public Assembly[] LoadSharedAssemblies(string directory, string? hostAssemblyPath) =>
        LoadSharedAssemblies(directory, hostAssemblyPath, null);

    public Assembly[] LoadSharedAssemblies(string directory, string? hostAssemblyPath, Action<string>? reportTiming) =>
        LoadSharedAssemblies(directory, hostAssemblyPath, reportTiming, null, null);

    public Assembly[] LoadSharedAssemblies(string directory, string? hostAssemblyPath, Action<string>? reportTiming,
        IReadOnlySet<string>? deferredNames, IDictionary<string, Lazy<Assembly>>? deferred)
    {
        var total = reportTiming != null ? System.Diagnostics.Stopwatch.StartNew() : null;
        var timings = reportTiming != null ? new List<(string Name, double Metadata, double Resolve, double Load)>() : null;
        double Mark() => total?.Elapsed.TotalMilliseconds ?? 0;
        // Another executable (e.g. the bundled CLI) can place additional DLLs in
        // this directory. Only the host's dependency closure is shared by the host.
        var hostResolver = hostAssemblyPath == null ? null : new AssemblyDependencyResolver(hostAssemblyPath);
        var resolverMs = Mark();
        var assemblies = new List<Assembly>();
        var platformSkipped = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.dll").Where(IsSharedManaged))
        {
            // Platform dependencies already have their own binding rules in the plugin load context.
            if (PluginAssemblySession.PluginLoadContext.IsPlatformAssembly(Path.GetFileNameWithoutExtension(file)))
            {
                platformSkipped++;
                continue;
            }
            var start = Mark();
            AssemblyName name;
            try { name = AssemblyName.GetAssemblyName(file); }
            catch (BadImageFormatException)
            {
                // Self-contained runtime also has System.* native DLLs.
                timings?.Add((Path.GetFileName(file), Mark() - start, 0, 0));
                continue;
            }
            var metadata = Mark() - start;
            start = Mark();
            var resolved = hostResolver == null || hostResolver.ResolveAssemblyToPath(name) != null;
            var resolve = Mark() - start;
            start = Mark();
            var defer = resolved && deferred != null && deferredNames?.Contains(name.Name!) == true;
            if (defer)
            {
                deferred!.Add(name.Name!, new Lazy<Assembly>(() =>
                {
                    var loadStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(name);
                    reportTiming?.Invoke(FormattableString.Invariant($"shared assembly on demand: {name.Name} ({System.Diagnostics.Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds:F1} ms)"));
                    return assembly;
                }));
            }
            else if (resolved) assemblies.Add(Assembly.Load(name));
            timings?.Add((Path.GetFileName(file), metadata, resolve, resolved && !defer ? Mark() - start : 0));
        }
        if (timings != null && reportTiming != null)
        {
            var elapsed = Mark();
            var metadata = timings.Sum(t => t.Metadata);
            var resolve = timings.Sum(t => t.Resolve);
            var load = timings.Sum(t => t.Load);
            var slowest = timings.OrderByDescending(t => t.Metadata + t.Resolve + t.Load).Take(8)
                .Select(t => FormattableString.Invariant($"{t.Name}(metadata={t.Metadata:F1},resolve={t.Resolve:F1},load={t.Load:F1})"));
            reportTiming(FormattableString.Invariant($"startup shared-assemblies detail (ms): total={elapsed:F1}, candidates={timings.Count + platformSkipped}, platform-skipped={platformSkipped}, loaded={assemblies.Count}, deferred={deferred?.Count ?? 0}, resolver-init={resolverMs:F1}, enumeration-and-overhead={Math.Max(0, elapsed - resolverMs - metadata - resolve - load):F1}, metadata={metadata:F1}, resolve={resolve:F1}, load={load:F1}; slowest=[{string.Join(", ", slowest)}]"));
        }
        return assemblies.ToArray();
    }

    private bool IsSharedManaged(string filename)
    {
        var name = Path.GetFileNameWithoutExtension(filename);
        return SharedAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase)
            || SharedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsShared(string filename)
    {
        if (IsSharedManaged(filename)) return true;
        if (SharedNativeLibraries is not { Length: > 0 } native) return false;
        var name = Path.GetFileNameWithoutExtension(filename);
        var trimmed = name.StartsWith("lib", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
        return Array.Exists(native, entry =>
            string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
