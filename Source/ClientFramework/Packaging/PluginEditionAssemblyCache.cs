using System.Security.Cryptography;
using static Heron.ClientFramework.Plugins.BuildReceipt;

namespace Heron.ClientFramework.Plugins;

/// <summary>Content validation shared by the product build and CLI external-package assembly.</summary>
public static class PluginEditionAssemblyCache
{
    public static PluginEditionLock Assemble(
        PluginEdition edition,
        IEnumerable<PluginPackage> packages,
        string destination,
        IPluginFileFilter? fileFilter = null,
        string hostAPI = "1")
    {
        var root = Path.GetFullPath(destination);
        var plan = new PluginAssemblyPlan(edition, packages, hostAPI);
        var locked = plan.Lock;
        var stampPath = Path.Combine(root, ".plugin-assembly.fingerprint");
        var input = InputDigest(edition, plan.Selected, root, fileFilter, hostAPI);
        if (Matches(stampPath, input, () => OutputDigest(root)))
        {
            foreach (var file in new[] { stampPath, Path.Combine(root, "edition.json"), Path.Combine(root, "plugins.lock.json") })
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
            Console.WriteLine($"Client plugin assembly is up-to-date: {root}");
            return locked;
        }

        PluginEditionAssembler.Assemble(plan, root, fileFilter);
        new BuildReceipt(input, OutputDigest(root)).Write(stampPath);
        return locked;
    }

    private static string InputDigest(PluginEdition edition, IReadOnlyList<PluginPackage> packages, string hostRoot, IPluginFileFilter? fileFilter, string hostAPI)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendText(hash, "plugin-assembly-v5:" + PluginHostAPIVersion.Parse(hostAPI) + ":" + fileFilter?.Fingerprint);
        AppendText(hash, edition.ToJson());
        AppendFile(hash, "assembler", typeof(PluginEditionAssembler).Assembly.Location);
        AppendFile(hash, "resolver", typeof(PluginAssemblyCompatibility).Assembly.Location);
        AppendOptionalFile(hash, "host-api", Path.Combine(hostRoot, "host-api.json"));
        var hostFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages.OrderBy(package => package.Manifest.Id, StringComparer.Ordinal))
        {
            AppendText(hash, package.Manifest.Id);
            AppendText(hash, package.Manifest.Version);
            foreach (var file in Files(package.Directory))
            {
                var relative = Path.GetRelativePath(package.Directory, file);
                if (fileFilter?.Include(relative) == false) continue;
                AppendFile(hash, relative.Replace('\\', '/'), file);
                // Sharing decisions depend on host assemblies and culture satellites, including their absence.
                if (Path.GetDirectoryName(file) == package.Directory || relative.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                    hostFiles.Add(relative);
            }
        }
        foreach (var relative in hostFiles.Order(StringComparer.Ordinal))
            AppendOptionalFile(hash, "host/" + relative.Replace('\\', '/'), Path.Combine(hostRoot, relative));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string OutputDigest(string root)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendFile(hash, "edition.json", Path.Combine(root, "edition.json"));
        AppendFile(hash, "plugins.lock.json", Path.Combine(root, "plugins.lock.json"));
        foreach (var plugin in PluginEditionPackaging.BuiltinDirectories(root).Order(StringComparer.Ordinal))
            foreach (var file in Files(plugin))
                AppendFile(hash, Path.GetRelativePath(root, file).Replace('\\', '/'), file);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<string> Files(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal);
}
