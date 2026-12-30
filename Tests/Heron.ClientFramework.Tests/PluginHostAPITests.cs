using System.Text.Json;
using Heron.ClientControls.Buttons;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Plugins;
using Heron.ClientFramework.Runtime;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md#host-interface-identity")]
public sealed class PluginHostAPITests
{
    private static PluginManifest Manifest(string api) => new()
    {
        Id = "fixture", Version = "1.0.0", HostAPI = api,
        Modules = [new("main", "main.dll", "Fixture")]
    };

    [Theory]
    [InlineData("7", "7.0", true)]
    [InlineData("7.0", "7", true)]
    [InlineData("7", "7.2", true)]
    [InlineData("7.2", "7.10", true)]
    [InlineData("7.2", "7.2", true)]
    [InlineData("7.10", "7.2", false)]
    [InlineData("7.1", "7", false)]
    [InlineData("8.0", "7.2", false)]
    [InlineData("7.0", "8.0", false)]
    public void CompatibilityRequiresTheSameMajorAndSufficientMinor(string required, string host, bool supported)
    {
        var manifest = Manifest(required);
        if (supported)
        {
            Assert.Single(PluginDependencyGraph.Resolve([manifest], [manifest.Id], host).LoadOrder);
            return;
        }

        var error = Assert.Throws<InvalidDataException>(() =>
            PluginDependencyGraph.Resolve([manifest], [manifest.Id], host));
        Assert.Contains(PluginHostAPIVersion.Parse(required).ToString(), error.Message);
        Assert.Contains(PluginHostAPIVersion.Parse(host).ToString(), error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("7.0.0")]
    [InlineData("7.")]
    [InlineData("-1")]
    [InlineData("unknown")]
    [InlineData("7.2147483648")]
    public void BothManifestsRequireAValidHostAPI(string? version)
    {
        using var fixture = new FrameworkTestDirectory();
        var manifest = Path.Combine(fixture.Path, "plugin.json");
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        File.WriteAllText(manifest, JsonSerializer.Serialize(Manifest(version!), options));
        Assert.Contains("host_api", Assert.Throws<InvalidDataException>(() => PluginPackage.Read(manifest)).Message);
        var policy = Path.Combine(fixture.Path, "host-api.json");
        File.WriteAllText(policy, JsonSerializer.Serialize(new
        {
            host_api = version, shared_assemblies = Array.Empty<string>(), shared_prefixes = Array.Empty<string>()
        }, options));
        Assert.Contains("host_api", Assert.Throws<InvalidDataException>(() => PluginHostPolicy.Read(policy)).Message);
    }

    [Fact]
    public void SharedPreloadLeavesPlatformAssembliesToRuntimeBinding()
    {
        using var fixture = new FrameworkTestDirectory();
        var platform = typeof(object).Assembly;
        var contract = typeof(IClientPluginModule).Assembly;
        foreach (var assembly in new[] { platform, contract })
            File.Copy(assembly.Location, Path.Combine(fixture.Path, Path.GetFileName(assembly.Location)));

        var policy = new PluginHostPolicy("7.2", [platform.GetName().Name!, contract.GetName().Name!], []);
        Assert.Same(contract, Assert.Single(policy.LoadSharedAssemblies(fixture.Path)));
    }

    [Fact]
    public async Task CurrentSharedContractsResolveByIdentityAndActivatePluginsCompiledAgainstPreviousVersions()
    {
        var policy = PluginHostPolicy.Read(Path.Combine(AppContext.BaseDirectory, "host-api.json"));
        var shared = policy.LoadSharedAssemblies(AppContext.BaseDirectory);
        Type[] contracts = [typeof(IClientPluginModule), typeof(ClientPluginHostCore),
            typeof(PluginHostPolicy), typeof(IconButton)];
        foreach (var contract in contracts)
        {
            var assembly = Assert.Single(shared, assembly => assembly.GetName().Name == contract.Assembly.GetName().Name);
            Assert.Same(contract, assembly.GetType(contract.FullName!, throwOnError: true));
        }

        var package = PluginPackage.Read(Path.Combine(AppContext.BaseDirectory, "plugins/BaselineContract/plugin.json"));
        Assert.Single(PluginDependencyGraph.Resolve([package.Manifest], [package.Manifest.Id], "7.2").LoadOrder);
        var registry = new ClientPluginRegistry();
        await using var instance = new ClientPluginInstance(package, shared, registry);
        await instance.StartAsync(CancellationToken.None);
        var command = Assert.Single(registry.Commands);
        Assert.Equal(typeof(IconButton).Assembly.GetName().Name, command.Title);
        await command.Execute(CancellationToken.None);
        await instance.StopAsync(CancellationToken.None);
        Assert.Empty(registry.Commands);
    }
}
