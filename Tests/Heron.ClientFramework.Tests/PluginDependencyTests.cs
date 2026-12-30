using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md")]
public class PluginDependencyTests
{
    private static PluginManifest Plugin(string id, params PluginDependency[] dependencies) => new()
    {
        Id = id, Version = "1.0.0", HostAPI = "1",
        Modules = [new("Main", "main.dll", "Main")], Dependencies = dependencies
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ProvidersLoadBeforeConsumersUnlessAnOptionalProviderIsUnselected(bool optional, bool selected)
    {
        var service = Plugin("service");
        var app = Plugin("app", new PluginDependency(service.Id, ">=1.0.0 <2.0.0", optional));
        string[] roots = selected ? [app.Id, service.Id] : [app.Id];
        var result = PluginDependencyGraph.Resolve([app, service, Plugin("unused")], roots, "1");
        string[] expected = optional && !selected ? [app.Id] : [service.Id, app.Id];
        Assert.Equal(expected, result.LoadOrder.Select(p => p.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolutionRejectsCyclesAndUnsatisfiedVersions(bool cycle)
    {
        var a = Plugin("a", new PluginDependency("b", cycle ? "1.0.0" : ">1.0.0"));
        var b = cycle ? Plugin("b", new PluginDependency("a", "1.0.0")) : Plugin("b");
        var error = Assert.Throws<InvalidDataException>(() => PluginDependencyGraph.Resolve([a, b], ["a"], "1"));
        if (cycle) Assert.Contains("a -> b -> a", error.Message);
    }
}
