using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Heron.ClientFramework.Plugins;

public sealed record PluginRuntime(string Directory, string Entry, params string[] DynamicAssemblies);

public static partial class PluginEditionPackaging
{
    private static bool SameContent(string left, string right)
    {
        using var a = File.OpenRead(left);
        using var b = File.OpenRead(right);
        return a.Length == b.Length && SHA256.HashData(a).SequenceEqual(SHA256.HashData(b));
    }

    /// <summary>Share a staged child executable's dependencies with its host after checking the entire component.</summary>
    public static void ShareComponent(string host, string component, params string[] entries)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (entries.Length == 0 || entries.Distinct(comparer).Count() != entries.Length || entries.Any(e => string.IsNullOrWhiteSpace(e) || Path.GetFileName(e) != e))
            throw new ArgumentException("Expected component entry file names.", nameof(entries));
        foreach (var entry in entries)
            if (!File.Exists(Path.Combine(component, entry)) || Path.Exists(Path.Combine(host, entry)))
                throw new InvalidDataException($"Missing or conflicting component entry: {entry}");

        var files = Directory.EnumerateFiles(component, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(component, path)).ToArray();
        var dependencies = files.Except(entries, comparer).ToArray();
        foreach (var relative in dependencies)
        {
            var target = Path.Combine(host, relative);
            if (!File.Exists(target) || !SameContent(Path.Combine(component, relative), target))
                throw new InvalidDataException($"Component/host dependency mismatch: {relative}");
        }
        foreach (var entry in entries) File.Move(Path.Combine(component, entry), Path.Combine(host, entry));
        foreach (var relative in dependencies) File.Delete(Path.Combine(component, relative));
    }

    public static void PruneSharedResources(string host, string plugin, PluginHostPolicy policy,
        string pattern, params string[] cultures)
    {
        const string suffix = ".resources.dll";
        foreach (var directory in Directory.EnumerateDirectories(plugin))
        foreach (var resource in Directory.EnumerateFiles(directory, pattern))
        {
            var name = Path.GetFileName(resource);
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var parent = name[..^suffix.Length] + ".dll";
            if (!policy.IsShared(parent) || !File.Exists(Path.Combine(host, parent))
                || File.Exists(Path.Combine(plugin, parent))) continue;
            var culture = Path.GetFileName(directory);
            var shared = Path.Combine(host, culture, name);
            if ((cultures.Length != 0 && !cultures.Contains(culture, StringComparer.OrdinalIgnoreCase))
                || (File.Exists(shared) && SameContent(resource, shared)))
                File.Delete(resource);
        }
    }

    public static HashSet<string> AssemblyNames(JsonNode manifest, string[]? types = null)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (manifest["libraries"] is not JsonObject libraries || manifest["targets"] is not JsonObject targets) return names;
        foreach (var target in targets)
        {
            if (target.Value is not JsonObject assemblies) continue;
            foreach (var (key, entry) in assemblies)
            {
                var type = libraries[key]?["type"]?.GetValue<string>();
                if (type is null || (types is not null && !types.Contains(type))) continue;
                foreach (var assetGroup in new[] { "runtime", "resources", "runtimeTargets" })
                {
                    if (entry?[assetGroup] is not JsonObject assets) continue;
                    foreach (var asset in assets) names.Add(Path.GetFileName(asset.Key));
                }
            }
        }
        return names;
    }

    public static IReadOnlyList<string> UnlistedFiles(string app, Func<PluginPackage, PluginRuntime?>? runtimeFor = null)
    {
        var root = Path.GetFullPath(app);
        var pluginRoot = Path.Combine(root, "plugins");
        if (!Directory.Exists(pluginRoot)) return [];
        var unexpected = new List<string>();
        foreach (var manifest in Directory.EnumerateFiles(pluginRoot, "plugin.json", SearchOption.AllDirectories))
        {
            var package = PluginPackage.Read(manifest);
            var runtime = runtimeFor?.Invoke(package);
            var entries = package.Manifest.Modules.Select(m => Path.ChangeExtension(package.ResolveFile(m.Assembly), null)!).ToArray();
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var graphs = entries.Select(e => e + ".deps.json").Where(File.Exists).ToArray();
            foreach (var graph in graphs) listed.UnionWith(ReadGraph(graph));
            if (graphs.Length == 0 && runtime == null) continue;

            var nested = runtime == null ? null : package.ResolveFile(runtime.Directory) + Path.DirectorySeparatorChar;
            var child = runtime == null ? null : Path.Combine(nested!, runtime.Entry);
            var childAssets = child == null ? null : ReadGraph(child + ".deps.json");
            foreach (var file in Directory.EnumerateFiles(package.Directory, "*", SearchOption.AllDirectories))
            {
                var inRuntime = nested != null && file.StartsWith(nested, StringComparison.OrdinalIgnoreCase);
                if (inRuntime && runtime!.DynamicAssemblies.Any(a => file.Equals(Path.Combine(nested!, a), StringComparison.OrdinalIgnoreCase))) continue;
                if (!inRuntime && graphs.Length == 0) continue;
                var suffix = file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ? ".deps.json"
                    : file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) ? ".runtimeconfig.json" : null;
                if (suffix != null)
                {
                    var entry = file[..^suffix.Length];
                    if (inRuntime ? !entry.Equals(child, StringComparison.OrdinalIgnoreCase)
                        : !entries.Contains(entry, StringComparer.OrdinalIgnoreCase))
                        unexpected.Add(Path.GetRelativePath(root, file));
                }
                else if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && !(inRuntime ? childAssets! : listed).Contains(Path.GetFileName(file)) && TryReadAssemblyName(file) != null)
                    unexpected.Add(Path.GetRelativePath(root, file));
            }
        }
        return unexpected.Order(StringComparer.Ordinal).ToArray();

        static HashSet<string> ReadGraph(string path) => AssemblyNames(JsonNode.Parse(File.ReadAllText(path))
            ?? throw new InvalidDataException($"Empty dependency graph: {path}"));
    }
}
