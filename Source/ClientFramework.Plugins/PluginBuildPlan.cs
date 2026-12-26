namespace Heron.ClientFramework.Plugins;

public sealed record PluginBuildPlan(PluginEditionLock Lock, string[] Projects)
{
    public static IEnumerable<string> Discover(string root, IEnumerable<string>? additional = null) =>
        (Directory.Exists(root) ? Directory.EnumerateDirectories(root) : Enumerable.Empty<string>())
            .Concat(additional ?? []).Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static PluginPackage[] ExternalPackages(PluginEdition edition, IEnumerable<string>? additional = null) =>
        edition.GetExternalPackageDirectories(additional)
            .Select(directory => Path.Combine(directory, "plugin.json"))
            .Select(path => (Path: path, Manifest: PluginPackage.ReadManifest(path)))
            .Where(p => edition.SupportsPlugin(p.Manifest.Id, edition.TargetPlatform ?? PluginEdition.CurrentPlatform))
            .Select(p => PluginPackage.Open(p.Path, p.Manifest)).ToArray();

    public static PluginBuildPlan Resolve(PluginEdition edition, string hostApi, IEnumerable<string> directories,
        IEnumerable<PluginPackage> external)
    {
        var packages = external.Select(p => p.Manifest).ToArray();
        var ids = packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(edition.ExternalPluginIds);
        var sources = Sources(directories).Where(p => !ids.Contains(p.Manifest.Id)).ToArray();
        var graph = edition.Resolve(sources.Select(p => p.Manifest).Concat(packages), hostApi);
        var entries = graph.LoadOrder.Select(p => new PluginLockEntry(p.Id, p.Version)).ToArray();
        return new(new(edition.Name, hostApi, entries), SelectProjects(graph, sources));
    }

    // External components may still be building. Never use an earlier output as their manifest.
    public static string[] SourceProjects(PluginEdition edition, string hostApi, IEnumerable<string> directories)
    {
        var deferred = edition.ExternalPluginIds;
        var local = edition with { Plugins = edition.Plugins.Where(id => !deferred.Contains(id)).ToArray() };
        var sources = Sources(directories).Where(p => !deferred.Contains(p.Manifest.Id)).ToArray();
        var manifests = sources.Select(p => p.Manifest with
        {
            Dependencies = p.Manifest.Dependencies.Where(d => !deferred.Contains(d.Id)).ToArray()
        });
        return SelectProjects(local.Resolve(manifests, hostApi), sources);
    }

    private static IEnumerable<(string Directory, PluginManifest Manifest)> Sources(IEnumerable<string> directories)
    {
        foreach (var directory in directories)
        {
            var path = Path.Combine(directory, "plugin.json");
            if (File.Exists(path) && Directory.EnumerateFiles(directory, "*.csproj").Any())
                yield return (directory, PluginPackage.ReadManifest(path));
        }
    }

    private static string[] SelectProjects(PluginResolution graph, (string Directory, PluginManifest Manifest)[] sources)
    {
        var ids = graph.LoadOrder.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return sources.Where(p => ids.Contains(p.Manifest.Id))
            .Select(p => Directory.EnumerateFiles(p.Directory, "*.csproj").Single())
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string OutputDirectory(string source, string configuration) =>
        Path.Combine(source, "bin", configuration, "net8.0");

    public static IEnumerable<PluginPackage> BuiltPackages(PluginEdition edition, IEnumerable<string> directories,
        string configuration, IReadOnlyCollection<PluginPackage> external)
    {
        var ids = external.Select(p => p.Manifest.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(edition.ExternalPluginIds);
        foreach (var directory in directories)
        {
            var path = Path.Combine(OutputDirectory(directory, configuration), "plugin.json");
            if (!File.Exists(path)) continue;
            var manifest = PluginPackage.ReadManifest(path);
            if (!ids.Contains(manifest.Id) && edition.SupportsPlugin(manifest.Id, edition.TargetPlatform ?? PluginEdition.CurrentPlatform))
                yield return PluginPackage.Open(path, manifest);
        }
        foreach (var package in external) yield return package;
    }
}
