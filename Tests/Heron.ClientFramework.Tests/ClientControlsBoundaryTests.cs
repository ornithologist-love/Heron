using System.Text.Json;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-controls.md#clientcontrols-与控件-gallery")]
public sealed class ClientControlsBoundaryTests
{
    [Theory]
    [Anchor("Docs/client-framework.md#heron-client-launcher")]
    [InlineData("Source/ClientControls/Controls/Heron.ClientControls.csproj", false)]
    [InlineData("Source/ClientFramework/Desktop/Heron.ClientFramework.Desktop.csproj", true)]
    public async Task ClientLayersRespectProjectAndRuntimeBoundaries(string projectPath, bool desktop)
    {
        using var project = await FrameworkBuild.EvaluateAsync(projectPath,
            FrameworkBuild.CurrentConfiguration, "TargetPath", "-getItem:ProjectReference");
        var source = Path.Combine(FrameworkBuild.RepositoryRoot, "Source");
        foreach (var reference in project.RootElement.GetProperty("Items").GetProperty("ProjectReference").EnumerateArray())
        {
            var path = reference.GetProperty("FullPath").GetString()!;
            var relative = Path.GetRelativePath(source, path);
            Assert.False(Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == "..",
                $"{projectPath} has a project reference outside Heron/Source: {path}");
            AssertAllowed(Path.GetFileNameWithoutExtension(path), desktop);
        }

        var assembly = project.RootElement.GetProperty("Properties").GetProperty("TargetPath").GetString()!;
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(assembly, ".deps.json")));
        var manifest = deps.RootElement;
        var libraries = manifest.GetProperty("libraries");
        var rootLibrary = Assert.Single(libraries.EnumerateObject().Where(library =>
            LibraryName(library.Name) == Path.GetFileNameWithoutExtension(assembly)));
        Assert.Equal("project", rootLibrary.Value.GetProperty("type").GetString());
        var heronProjects = Directory.EnumerateFiles(source, "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The desktop csproj keeps its original assembly identity for installed plugins.
        heronProjects.Add(Path.GetFileNameWithoutExtension(assembly));
        foreach (var library in libraries.EnumerateObject())
        {
            var name = LibraryName(library.Name);
            AssertAllowed(name, desktop);
            if (library.Value.GetProperty("type").GetString() == "project")
                Assert.Contains(name, heronProjects);
        }

        foreach (var target in manifest.GetProperty("targets").EnumerateObject())
        foreach (var library in target.Value.EnumerateObject())
        foreach (var assetKind in new[] { "runtime", "runtimeTargets" })
        {
            if (!library.Value.TryGetProperty(assetKind, out var assets)) continue;
            foreach (var asset in assets.EnumerateObject())
                AssertAllowed(Path.GetFileNameWithoutExtension(asset.Name), desktop);
        }
    }

    private static string LibraryName(string nameAndVersion) => nameAndVersion.Split('/')[0];

    private static void AssertAllowed(string name, bool desktop)
    {
        if (desktop)
        {
            Assert.False(name.Contains("Pregel", StringComparison.OrdinalIgnoreCase)
                || name.Contains("HeronAI", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Desktop.AI", StringComparison.OrdinalIgnoreCase),
                $"Desktop shell depends on {name}.");
            return;
        }
        if (name.StartsWith("Heron.", StringComparison.OrdinalIgnoreCase)) name = name["Heron.".Length..];
        string[] forbidden = ["Ksf", "Client.Host", "ClientFramework.Desktop", "ClientFramework.Infrastructure",
            "ClientFramework.Plugins", "Pregel", "AutomationTenants"];
        Assert.False(forbidden.Any(prefix => name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)), $"ClientControls depends on {name}.");
    }
}
