using System.Text.Json;
using System.Reflection;
using System.Runtime.Loader;

namespace Heron.ClientFramework.Plugins;

public sealed record PluginHostPolicy(
    string HostApi,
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
        PluginHostApiVersion.Parse(policy.HostApi);
        return policy;
    }
    public Assembly[] LoadSharedAssemblies(string directory) => LoadSharedAssemblies(directory, null);

    public Assembly[] LoadSharedAssemblies(string directory, string? hostAssemblyPath)
    {
        // Another executable (e.g. the bundled CLI) can place additional DLLs in
        // this directory. Only the host's dependency closure is shared by the host.
        var hostResolver = hostAssemblyPath == null ? null : new AssemblyDependencyResolver(hostAssemblyPath);
        var assemblies = new List<Assembly>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.dll").Where(IsSharedManaged))
        {
            AssemblyName name;
            try { name = AssemblyName.GetAssemblyName(file); }
            catch (BadImageFormatException) { continue; } // Self-contained runtime also has System.* native DLLs.
            if (hostResolver != null && hostResolver.ResolveAssemblyToPath(name) == null) continue;
            assemblies.Add(Assembly.Load(name));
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
