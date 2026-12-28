using System.Diagnostics;

namespace Heron.ClientFramework.Plugins;

public static class ComponentBuildCache
{
    private static readonly Lazy<string> SdkVersion = new(() =>
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", "--version")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })
            ?? throw new InvalidOperationException("Could not determine dotnet SDK version.");
        var version = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException("Could not determine dotnet SDK version.");
        return version;
    });

    public static async Task RunAsync(string receiptPath, string name, IEnumerable<string> inputs,
        IEnumerable<string> outputs, string options, Func<Task> build)
    {
        var directories = outputs.Select(Path.GetFullPath).ToArray();
        var context = options + ":sdk=" + SdkVersion.Value;
        var input = Hash(inputs, context);
        string OutputDigest() => Hash(directories.SelectMany(directory =>
            Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)), "output");

        if (directories.Length == 0) throw new ArgumentException("Expected output directories.", nameof(outputs));
        if (directories.All(Directory.Exists) && BuildReceipt.Matches(receiptPath, input, OutputDigest))
        {
            Console.WriteLine($"[reuse] component {name}: inputs and output verified");
            return;
        }
        Console.WriteLine($"[build] component {name}: inputs changed or output missing/changed");
        await build().ConfigureAwait(false);
        foreach (var directory in directories)
            if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any())
                throw new InvalidDataException($"Component {name} produced no output in {directory}.");
        if (Hash(inputs, context) != input)
            throw new InvalidDataException("Component inputs changed during build; retry: " + name);
        new BuildReceipt(input, OutputDigest()).Write(receiptPath);
    }

    private static string Hash(IEnumerable<string> files, string context) =>
        BuildReceipt.Digest(files.Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Select(file => (file, file)), context);
}
