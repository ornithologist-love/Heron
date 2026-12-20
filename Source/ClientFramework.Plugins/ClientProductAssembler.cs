using System.Text.Json;

namespace Heron.ClientFramework.Plugins;

/// <summary>Composes already-built host and plugin packages without evaluating source projects.</summary>
public static class ClientProductAssembler
{
    private const string ReceiptName = ".client-product.json";

    public static PluginEditionLock Assemble(PluginEdition edition, string hostDirectory,
        IEnumerable<PluginPackage> candidates, string destination, bool debug = false,
        IPluginFileFilter? fileFilter = null, string? debugExecutableName = null) =>
        Assemble(Prepare(edition, hostDirectory, candidates), hostDirectory, destination, debug, fileFilter, debugExecutableName);

    public static PluginAssemblyPlan Prepare(PluginEdition edition, string hostDirectory, IEnumerable<PluginPackage> candidates)
    {
        var policy = Path.Combine(hostDirectory, "host-api.json");
        if (!File.Exists(policy)) throw new FileNotFoundException("Built host is missing host-api.json.", policy);
        return new PluginAssemblyPlan(edition, candidates, PluginHostPolicy.Read(policy).HostApi);
    }

    public static PluginEditionLock Assemble(PluginAssemblyPlan plan, string hostDirectory, string destination,
        bool debug = false, IPluginFileFilter? fileFilter = null, string? debugExecutableName = null,
        string? productExecutable = null, IReadOnlyList<string>? additionalHostFiles = null)
    {
        var host = Path.GetFullPath(hostDirectory);
        var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (debug && string.IsNullOrWhiteSpace(debugExecutableName))
            throw new ArgumentException("A Debug product requires its host executable name.", nameof(debugExecutableName));
        if (output.Equals(host, StringComparison.OrdinalIgnoreCase)
            || output.StartsWith(host + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Product output must be separate from its host build input.");
        var locked = plan.Lock;
        var hostApi = PluginHostPolicy.Read(Path.Combine(host, "host-api.json")).HostApi;
        if (PluginHostApiVersion.Parse(hostApi).ToString() != locked.HostApi)
            throw new InvalidDataException("The assembly plan targets a different host API.");
        var packages = plan.Selected;
        var hostFiles = HostFiles(host).ToDictionary(file => Path.GetRelativePath(host, file),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (productExecutable != null)
        {
            if (Path.GetFileName(productExecutable) != productExecutable || productExecutable is "" or "." or ".."
                || string.IsNullOrWhiteSpace(debugExecutableName))
                throw new ArgumentException("Expected executable file names.");
            var original = Path.GetFileName(debugExecutableName);
            if (!hostFiles.Remove(original, out var executable))
                throw new FileNotFoundException("Missing host executable.", original);
            hostFiles.Add(productExecutable, executable);
        }
        foreach (var file in additionalHostFiles ?? [])
            hostFiles.Add(Path.GetFileName(file), file);
        var inputs = hostFiles.Select(pair => ("host/" + pair.Key, pair.Value))
            .Concat(packages.SelectMany(package => Files(package.Directory).Select(file =>
                (package.Manifest.Id + "/" + Path.GetRelativePath(package.Directory, file), file))))
            .Append(("assembler", typeof(ClientProductAssembler).Assembly.Location));
        var origin = debug ? Path.Combine(host, debugExecutableName!) : null;
        var input = BuildReceipt.Digest(inputs, plan.Edition.ToJson() + ":debug=" + origin + ":filter=" + fileFilter?.Fingerprint);
        if (BuildReceipt.Matches(Path.Combine(output, ReceiptName), input, () => OutputDigest(output)))
        {
            Console.WriteLine($"[reuse] product assembly: {output}");
            return locked;
        }

        var parent = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(parent);
        var prefix = "." + Path.GetFileName(output) + ".assembly-";
        var staging = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
        var backup = staging + "-previous";
        var committed = false;
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var (relative, file) in hostFiles)
            {
                var target = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            PluginEditionPackaging.Copy(plan, staging, staging, fileFilter);
            if (debug)
                File.WriteAllText(Path.Combine(staging, "debug-origin.json"), JsonSerializer.Serialize(origin));
            new BuildReceipt(input, OutputDigest(staging)).Write(Path.Combine(staging, ReceiptName));
            if (Directory.Exists(output)) MoveDirectory(output, backup);
            try { MoveDirectory(staging, output); }
            catch
            {
                if (Directory.Exists(backup)) MoveDirectory(backup, output);
                throw;
            }
            committed = true;
            Console.WriteLine($"[build] product assembly: {output}");
            return locked;
        }
        finally
        {
            // Only this operation's verified sibling staging directories are disposable.
            foreach (var directory in new[] { staging, backup })
                if ((directory != backup || committed) && Path.GetDirectoryName(Path.GetFullPath(directory)) == parent
                    && Path.GetFileName(directory).StartsWith(prefix, StringComparison.Ordinal)
                    && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static IEnumerable<string> HostFiles(string root) => Files(root).Where(file =>
    {
        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
        return !relative.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase)
            && relative is not ("edition.json" or "plugins.lock.json" or ".plugin-assembly.fingerprint"
                or ReceiptName or "debug-origin.json");
    });

    private static IEnumerable<string> Files(string root)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Product input/output links are not supported: " + entry);
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (var file in Files(entry)) yield return file;
            }
            else yield return entry;
        }
    }

    private static void MoveDirectory(string source, string destination)
    {
        // A short-lived handle inside the tree can block a Windows rename even after all our streams close.
        ReadOnlySpan<int> delays = [25, 50, 100, 200, 400, 500, 725];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < delays.Length &&
                error is IOException or UnauthorizedAccessException &&
                error.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021) &&
                Directory.Exists(source) && !Path.Exists(destination))
            {
                Console.WriteLine($"[build] Retry rename {Path.GetFileName(source)} in {delays[attempt]}ms (0x{error.HResult:X8})");
                Thread.Sleep(delays[attempt]);
            }
        }
    }

    private static string OutputDigest(string root) => BuildReceipt.Digest(Files(root)
        .Where(file => Path.GetRelativePath(root, file) != ReceiptName)
        .Select(file => (Path.GetRelativePath(root, file), file)), "output");
}
