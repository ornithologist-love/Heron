using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Heron.Core.Process;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/package-workflow.md#versions-and-source-paths")]
public sealed class PackageSymbolTests
{
    private const string CoreProject = "Source/Core/Heron.Core.csproj";
    private const string VirtualRoot = "/_/Heron/";

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public async Task SymbolsUseTheSourcePathsAndStorageForTheirConfiguration(string configuration)
    {
        using var evaluated = await FrameworkBuild.EvaluateAsync(CoreProject, configuration,
            "DebugType,PathMap,Deterministic,TargetPath");
        var properties = evaluated.RootElement.GetProperty("Properties");
        var release = configuration == "Release";
        var physicalRoot = FrameworkBuild.RepositoryRoot.Replace('\\', '/') + "/";
        var pathMap = properties.GetProperty("PathMap").GetString()!.Replace('\\', '/');
        Assert.Equal(release ? "embedded" : "portable", properties.GetProperty("DebugType").GetString());
        if (release)
        {
            Assert.Equal("true", properties.GetProperty("Deterministic").GetString());
            Assert.Contains(pathMap.Split(','), entry =>
                entry.Equals(physicalRoot + "=" + VirtualRoot, StringComparison.OrdinalIgnoreCase));
        }
        else
            Assert.Empty(pathMap);

        // The test build provides the current configuration. Build the other through the normal project output.
        if (configuration != FrameworkBuild.CurrentConfiguration)
            await FrameworkBuild.DotnetAsync(["build", CoreProject, "-c", configuration, "--no-restore", "--nologo", "--disable-build-servers"]);

        var assembly = properties.GetProperty("TargetPath").GetString()!;
        using var pe = new PEReader(File.OpenRead(assembly));
        var entries = pe.ReadDebugDirectory();
        using var symbols = release
            ? pe.ReadEmbeddedPortablePdbDebugDirectoryData(Assert.Single(entries,
                entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb))
            : MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(assembly, ".pdb")));
        if (release)
        {
            var codeView = pe.ReadCodeViewDebugDirectoryData(Assert.Single(entries,
                entry => entry.Type == DebugDirectoryEntryType.CodeView));
            var pdbPath = codeView.Path.Replace('\\', '/');
            Assert.True(pdbPath.StartsWith(VirtualRoot, StringComparison.OrdinalIgnoreCase)
                || !pdbPath.Contains('/') && !Path.IsPathRooted(pdbPath), $"Release CodeView points at {codeView.Path}");
        }
        else
            Assert.DoesNotContain(entries, entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);

        var metadata = symbols.GetMetadataReader();
        const string sourceDirectory = "Source/Core/";
        var comparison = release || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sourceDocuments = metadata.Documents.Select(handle => metadata.GetString(metadata.GetDocument(handle).Name)
            .Replace('\\', '/')).Where(name => name.Contains("/" + sourceDirectory, comparison)).ToArray();
        Assert.NotEmpty(sourceDocuments);
        Assert.All(sourceDocuments, name => Assert.StartsWith((release ? VirtualRoot : physicalRoot) + sourceDirectory, name, comparison));
    }
}

internal static class FrameworkBuild
{
    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public static string CurrentConfiguration { get; } =
        typeof(FrameworkBuild).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;

    public static async Task<JsonDocument> EvaluateAsync(string project, string configuration,
        string properties, params string[] extraArguments)
    {
        var result = await DotnetAsync(["msbuild", project, "-nologo", $"-p:Configuration={configuration}",
            "-getProperty:" + properties, .. extraArguments]);
        return JsonDocument.Parse(result.StandardOutput);
    }

    public static async Task<ProcessResult> DotnetAsync(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await new DefaultProcessRunner().RunAsync(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            args, RepositoryRoot, cancellationToken: timeout.Token);
        Assert.True(result.ExitCode == 0, $"dotnet {string.Join(' ', args)}\n{result.StandardOutput}\n{result.StandardError}");
        return result;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Heron.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException("Heron.sln not found above the test output directory.");
    }
}
