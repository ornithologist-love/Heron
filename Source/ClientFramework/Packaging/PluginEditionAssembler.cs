namespace Heron.ClientFramework.Plugins;

/// <summary>
/// Atomically replaces the assembled built-in plugin payload in a Client output directory.
/// </summary>
public static class PluginEditionAssembler
{
    public static PluginEditionLock Assemble(
        PluginEdition edition,
        IEnumerable<PluginPackage> packages,
        string destination,
        IPluginFileFilter? fileFilter = null,
        string hostApi = "1") =>
        Assemble(new PluginAssemblyPlan(edition, packages, hostApi), destination, fileFilter);

    internal static PluginEditionLock Assemble(PluginAssemblyPlan plan, string destination, IPluginFileFilter? fileFilter)
    {
        var destinationRoot = Path.GetFullPath(destination);
        Directory.CreateDirectory(destinationRoot);
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(destinationRoot))?.FullName
            ?? throw new InvalidOperationException("Plugin destination must have a parent directory.");
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(destinationRoot));
        var operationId = Guid.NewGuid().ToString("N");
        var stagingRoot = Path.Combine(parent, $".{leaf}.plugin-staging-{operationId}");
        var backupRoot = Path.Combine(parent, $".{leaf}.plugin-backup-{operationId}");

        try
        {
            Directory.CreateDirectory(stagingRoot);
            var locked = PluginEditionPackaging.Copy(plan, stagingRoot, destinationRoot, fileFilter);
            Commit(stagingRoot, destinationRoot, backupRoot);
            return locked;
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
            TryDeleteDirectory(backupRoot);
        }
    }

    private static void Commit(string stagingRoot, string destinationRoot, string backupRoot)
    {
        string[] generatedFiles = ["edition.json", "plugins.lock.json"];
        var staged = PluginEditionPackaging.BuiltinDirectories(stagingRoot).Select(Path.GetFileName).ToArray();
        var previous = PluginEditionPackaging.BuiltinDirectories(destinationRoot).Select(Path.GetFileName).ToArray();
        Directory.CreateDirectory(backupRoot);

        try
        {
            foreach (var id in previous) Directory.Move(Path.Combine(destinationRoot, id!), Path.Combine(backupRoot, id!));

            foreach (var name in generatedFiles)
            {
                var current = Path.Combine(destinationRoot, name);
                if (File.Exists(current))
                    File.Move(current, Path.Combine(backupRoot, name));
            }

            foreach (var id in staged) Directory.Move(Path.Combine(stagingRoot, id!), Path.Combine(destinationRoot, id!));

            foreach (var name in generatedFiles)
                File.Move(Path.Combine(stagingRoot, name), Path.Combine(destinationRoot, name));
        }
        catch
        {
            foreach (var id in staged)
                if (!Directory.Exists(Path.Combine(stagingRoot, id!))) TryDeleteDirectory(Path.Combine(destinationRoot, id!));
            foreach (var name in generatedFiles)
            {
                var current = Path.Combine(destinationRoot, name);
                if (File.Exists(current))
                    File.Delete(current);
            }

            foreach (var id in previous)
                if (Directory.Exists(Path.Combine(backupRoot, id!))) Directory.Move(Path.Combine(backupRoot, id!), Path.Combine(destinationRoot, id!));

            foreach (var name in generatedFiles)
            {
                var backup = Path.Combine(backupRoot, name);
                if (File.Exists(backup))
                    File.Move(backup, Path.Combine(destinationRoot, name));
            }

            throw;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // A completed assembly remains valid if private scratch cleanup fails.
        }
    }
}
