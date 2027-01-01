using Heron.ClientFramework.Plugins;

namespace Heron.ClientHost;

/// <summary>
///     Assembles the plugins named on the command line into the launcher directory before the host starts.
///     <c>--plugins</c> points at package folders (a folder holding plugin.json) or at roots searched for them;
///     <c>--edition</c> chooses and orders plugins and adds its external package paths. Without an edition every
///     found package is enabled. A plugin the edition names but no package provides fails the start.
/// </summary>
internal static class HostAssembly
{
    public static void Run(HostOptions options, string hostDirectory)
    {
        var packages = options.PluginDirectories.SelectMany(Find).ToList();
        PluginEdition edition;
        if (options.Edition != null)
        {
            edition = PluginEdition.Read(options.Edition);
            packages.AddRange(edition.GetExternalPackageDirectories().SelectMany(Find));
        }
        else edition = new PluginEdition("host", packages.Select(p => p.Manifest.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        var hostAPI = PluginHostPolicy.Read(Path.Combine(hostDirectory, "host-api.json")).HostAPI;
        var locked = PluginEditionAssembler.Assemble(edition, Distinct(packages), hostDirectory, hostAPI: hostAPI);
        Console.WriteLine($"[assemble] edition={locked.Edition} plugins=[{string.Join(", ", locked.Plugins.Select(p => p.Id + "@" + p.Version))}]");
    }

#if DEBUG
    // Called only after taking the single-instance lock. Never replace the normal Debug edition.
    internal static string PrepareWatch(HostOptions options)
    {
        if (options.PluginDirectories is not [var source] || options.Edition != null ||
            Environment.GetEnvironmentVariable("HeronPluginTarget") is not { Length: > 0 } target)
            throw new InvalidDataException("Watch requires one plugin project.");
        var package = PluginPackage.Read(Path.Combine(source, "plugin.json"));
        var manifest = package.Manifest;
        if (!manifest.Modules.Any(module => string.Equals(package.ResolveFile(module.Assembly), target,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new InvalidDataException("The plugin manifest does not declare the selected project output.");
        if (Environment.GetEnvironmentVariable("HeronPluginL2") == "true" &&
            (manifest.UpdateMode != "hot_reload" || manifest.Modules is not [{ Load: "startup" }]))
            throw new InvalidDataException("Plugin L2 requires one hot_reload startup module.");

        var host = AppContext.BaseDirectory;
        var root = Path.Combine(host, "obj", "plugin-hmr");
        Directory.CreateDirectory(root);
        foreach (var previous in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(previous), "N", out _) ||
                (File.GetAttributes(previous) & FileAttributes.ReparsePoint) != 0) continue;
            try { Directory.Delete(previous, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not remove previous plugin stage {previous}: {error.Message}");
            }
        }

        var destination = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var hostAPI = PluginHostPolicy.Read(Path.Combine(host, "host-api.json")).HostAPI;
        PluginEditionPackaging.Copy(new PluginEdition("watch", [manifest.Id]), [package], destination, hostAPI, host);
        return destination;
    }
#endif

    private static IEnumerable<PluginPackage> Find(string directory)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Plugin directory not found: " + directory);
        var direct = Path.Combine(directory, "plugin.json");
        return File.Exists(direct)
            ? [PluginPackage.Read(direct)]
            : Directory.EnumerateFiles(directory, "plugin.json", SearchOption.AllDirectories).Select(PluginPackage.Read);
    }

    private static IEnumerable<PluginPackage> Distinct(IEnumerable<PluginPackage> packages) => packages
        .GroupBy(p => Path.GetFullPath(p.Directory), StringComparer.OrdinalIgnoreCase).Select(g => g.First());
}
