using System.Text.Json;
using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md")]
public sealed class PluginEditionPlatformTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heron-edition-tests-" + Guid.NewGuid().ToString("N"));
    public PluginEditionPlatformTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);
    private PluginEdition Read(string json, string file = "edition.json")
    {
        var path = Path.Combine(_root, file);
        File.WriteAllText(path, json);
        return PluginEdition.Read(path);
    }
    private static PluginManifest Manifest(string id, params PluginDependency[] dependencies) => new()
    {
        Id = id, Version = "1.0.0", HostAPI = "1", Modules = [new("Main", "main.dll", "Main")], Dependencies = dependencies
    };
    private PluginPackage Package(PluginManifest manifest)
    {
        var directory = Path.Combine(_root, manifest.Id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "main.dll"), "fixture");
        File.WriteAllText(Path.Combine(directory, "plugin.json"), JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
        return PluginPackage.Read(Path.Combine(directory, "plugin.json"));
    }

    [Fact]
    public void ExternalPathsSurviveBuildButAreOmittedAtRuntime()
    {
        var edition = ExternalEdition();
        var roundTrip = Read(edition.ToBuildJson(), "relocated.json");
        Assert.Equal(edition.PluginPackagePaths, roundTrip.PluginPackagePaths);
        var selected = roundTrip.ForPlatform("Mac");
        Assert.Equal(edition.ForPlatform("Mac").Plugins, selected.Plugins);
        var installed = Read(selected.ToJson(), "installed.json");
        Assert.Equal(selected.Plugins, installed.Plugins);
        Assert.Equal(selected.TargetPlatform, installed.TargetPlatform);
        Assert.Equal(selected.ExternalPluginIds, installed.ExternalPluginIds);
        Assert.Empty(installed.PluginPackagePaths);
        Assert.Empty(installed.ExternalPackages);
    }

    [Theory]
    [InlineData("{\"id\":\"app\",\"is_external_package\":true}")]
    [InlineData("{\"id\":\"app\",\"package_path\":\"somewhere\"}")]
    [InlineData("{\"id\":\"app\",\"platform_allow_list\":[\"OSX\"]}")]
    [InlineData("{\"id\":\"app\",\"platform_allow_list\":[\"Mac\",\"mac\"]}")]
    [InlineData("{\"id\":\"app\",\"platforms\":[\"Mac\"]}")]
    public void Invalid_items_fail_clearly(string item) =>
        Assert.Throws<InvalidDataException>(() => Read("{\"name\":\"invalid\",\"plugins\":[" + item + "]}"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FilteredDependencyCanOnlyBeOmittedWhenOptional(bool optional)
    {
        var edition = Read("""
            {"name":"deps","plugins":[
              {"id":"app","platform_allow_list":["Mac"]},
              {"id":"service","platform_allow_list":["Win64"]}
            ]}
            """).ForPlatform("Mac");
        var dependency = Manifest("service");
        var consumer = Manifest("app", new PluginDependency(dependency.Id, dependency.Version, optional));
        if (optional)
        {
            Assert.Equal(consumer.Id, Assert.Single(edition.Resolve([consumer, dependency], "1").LoadOrder).Id);
            return;
        }
        var error = Assert.Throws<InvalidDataException>(() => edition.Resolve([consumer, dependency], "1"));
        Assert.Contains(edition.TargetPlatform!, error.Message);
        Assert.Contains(consumer.Id, error.Message);
        Assert.Contains(dependency.Id, error.Message);
    }

    [Theory]
    [InlineData("Win64", new[] { "windows", "shared", "blocked" })]
    [InlineData("Mac", new[] { "shared" })]
    [InlineData("Linux", new string[0])]
    public void PlanningAndBothAssembliesRespectPlatformAllowAndDenyLists(string platform, string[] expected)
    {
        var edition = Read("""
            {"name":"mixed","plugins":[
              {"id":"windows","platform_allow_list":["Win64"]},
              {"id":"shared","platform_allow_list":["Win64","Mac"]},
              {"id":"blocked","platform_allow_list":["Win64","Mac"],"platform_deny_list":["Mac"]},
              {"id":"none","platform_allow_list":[]}
            ]}
            """).ForPlatform(platform);
        Assert.Equal(expected, edition.Plugins);
        var packages = new[] { "windows", "shared", "blocked", "none" }.Select(id => Package(Manifest(id))).ToArray();
        var plan = PluginEditionLock.Resolve(edition, packages, "1");
        var debug = PluginEditionAssembler.Assemble(edition, packages, Path.Combine(_root, "Debug"));
        var release = PluginEditionPackaging.Copy(edition, packages, Path.Combine(_root, "Release"));
        Assert.Equal(expected.Order(StringComparer.Ordinal), plan.Plugins.Select(plugin => plugin.Id));
        Assert.Equal(plan.Plugins, debug.Plugins);
        Assert.Equal(plan.Plugins, release.Plugins);
        Assert.Equal(edition.Plugins, Read(File.ReadAllText(Path.Combine(_root, "Debug/edition.json")), "installed.json").Plugins);
    }

    private PluginEdition ExternalEdition() => Read("""
        {"name":"external","plugins":[{
          "id":"app","is_external_package":true,
          "package_path":"outside/app","platform_allow_list":["Win64","Mac"]
        }]}
        """);
}
