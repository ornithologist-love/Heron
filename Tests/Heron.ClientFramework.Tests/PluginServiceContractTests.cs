using Heron.ClientFramework.Runtime;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-plugins.md#规则")]
public sealed class PluginServiceContractTests
{
    [Fact]
    public void APreviouslyImportedHandleTracksProviderRegistrationAndRevocation()
    {
        const string provider = "fixture.provider";
        const string version = "1.0.0";
        var registry = new ClientPluginRegistry();
        var handle = registry.ImportOptional<IFixtureService>(provider, version);
        var first = new FixtureService();
        var second = new FixtureService();

        Assert.Null(handle.Value);
        using (registry.Export<IFixtureService>(provider, version, first))
            Assert.Same(first, handle.Value);
        Assert.Null(handle.Value);
        using (registry.Export<IFixtureService>(provider, "2.0.0", second))
            Assert.Null(handle.Value);
        using (registry.Export<IFixtureService>(provider, version, second))
            Assert.Same(second, handle.Value);
    }

    private interface IFixtureService { }
    private sealed class FixtureService : IFixtureService { }
}
