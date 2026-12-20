using System.Text.Json;
using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md")]
public sealed class PluginDeliveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private string Write(string path, string content = "")
    {
        var file = Path.GetFullPath(path, _root);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    private string Manifest(string dir, string id, PluginDependency[] dependencies, params string[] modules) =>
        Write(dir + "/plugin.json", JsonSerializer.Serialize(new PluginManifest
        {
            Id = id, Version = "1.0.0", HostApi = "1", Dependencies = dependencies,
            Modules = modules.Select(m => new PluginModuleDescriptor(m, m + ".dll", "Main")).ToArray()
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));

    [Fact]
    public void ExternalDependencyShadowsSourceAndIsRequiredAtFinalResolution()
    {
        var edition = new PluginEdition("sample", ["panel"]) { ExternalPluginIds = new() { "data" } };
        var project = Write("src/panel/panel.csproj");
        Write("src/data/data.csproj");
        Manifest("src/panel", "panel", [new("data", "1.0.0")], "Panel");
        Manifest("src/data", "data", [], "Data");
        var sources = PluginBuildPlan.Discover(Path.Combine(_root, "src"));
        Assert.Equal(new[] { project }, PluginBuildPlan.SourceProjects(edition, "1", sources));
        Assert.Throws<InvalidDataException>(() => PluginBuildPlan.Resolve(edition, "1", sources, []));
        var path = Manifest("ext", "data", [], "Service");
        Write("ext/Service.dll");
        var plan = PluginBuildPlan.Resolve(edition, "1", sources, [PluginPackage.Read(path)]);
        Assert.Equal(new[] { project }, plan.Projects);
        Assert.Equal(["data", "panel"], plan.Lock.Plugins.Select(p => p.Id));
    }

    [Fact]
    public void ConflictLeavesEntireComponentIntact()
    {
        var entry = Write("child/main.exe");
        var shared = Write("child/shared.dll", "same");
        Write("shared.dll", "same");
        var conflict = Write("child/other.dll", "abc");
        Write("other.dll", "xyz");
        var child = Path.GetDirectoryName(entry)!;
        Assert.Throws<InvalidDataException>(() => PluginEditionPackaging.ShareComponent(_root, child, "main.exe"));
        Assert.True(File.Exists(entry) && File.Exists(shared) && File.Exists(conflict));
        Write("other.dll", "abc");
        PluginEditionPackaging.ShareComponent(_root, child, "main.exe");
        Assert.Empty(Directory.GetFiles(child));
        Assert.True(File.Exists(Path.Combine(_root, "main.exe")));
    }

    [Fact]
    public void ChecksAllModuleGraphsAndRejectsStaleSidecars()
    {
        Manifest("plugins/item", "item", [], "One", "Two");
        foreach (var name in new[] { "One", "Two" })
        {
            File.Copy(typeof(PluginPackage).Assembly.Location, Write($"plugins/item/{name}.dll"), true);
            Write($"plugins/item/{name}.deps.json", JsonSerializer.Serialize(new
            {
                libraries = new { item = new { type = "project" } },
                targets = new { sample = new { item = new { runtime = new Dictionary<string, object> { [name + ".dll"] = new { } } } } }
            }));
        }
        var stale = Write("plugins/item/Old.runtimeconfig.json");
        Assert.Equal([Path.GetRelativePath(_root, stale)], PluginEditionPackaging.UnlistedFiles(_root));
    }
}
