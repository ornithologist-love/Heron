using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Heron.ClientFramework.Plugins;
using Heron.ClientFramework.PluginProbe.Contracts;
using FluentAssertions;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md")]
[Anchor("Docs/client-framework.md")]
public sealed class PluginLoadingTests
{
    private static PluginPackage Package(string name) => PluginPackage.Read(
        Path.Combine(AppContext.BaseDirectory, "plugins", name, "plugin.json"));

    [Fact]
    public void IncompatibleSharedContractIsRejectedInsteadOfLoadingAPrivateCopy()
    {
        var incompatible = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Heron.ClientFramework.PluginProbe.Contracts") { Version = new Version(9, 0, 0, 0) },
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        using var session = new PluginAssemblySession(Package("Managed1"), [incompatible]);
        Action create = () => session.Create<IProbe>("main");
        create.Should().Throw<Exception>().Which.ToString().Should().Contain("Shared assembly mismatch");
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shared-assembly-compatibility")]
    public void DeferredSharedContractResolvesOnceAcrossPluginSessions()
    {
        var contract = typeof(IProbe).Assembly;
        var loads = 0;
        var shared = new Dictionary<string, Lazy<Assembly>>(StringComparer.OrdinalIgnoreCase)
        {
            [contract.GetName().Name!] = new(() => { loads++; return contract; })
        };
        using var first = new PluginAssemblySession(Package("Managed1"), [], null, null, shared);
        using var second = new PluginAssemblySession(Package("Managed2"), [], null, null, shared);
        Assert.Equal(0, loads);
        Assert.IsAssignableFrom<IProbe>(first.Create<IProbe>("main"));
        Assert.IsAssignableFrom<IProbe>(second.Create<IProbe>("main"));
        Assert.Equal(1, loads);
    }

    [Fact]
    public void PrivateDependenciesRemainIsolatedAndStoppingReleasesWorkersAndContexts()
    {
        var references = LoadBoth();
        foreach (var reference in references) AssertCollected(reference);
    }

    [Fact]
    [Anchor("Docs/client-framework.md#shared-assembly-compatibility")]
    public void MissingPrivateDependencyCannotBindToTheDefaultContext()
    {
        const string dependency = "Heron.ClientFramework.PluginProbe.Private";
        var complete = Package("Managed1");
        using var fixture = new TemporaryFolder();
        foreach (var file in Directory.EnumerateFiles(complete.Directory))
        {
            if (Path.GetFileNameWithoutExtension(file) != dependency)
                File.Copy(file, Path.Combine(fixture.Path, Path.GetFileName(file)));
        }
        var incomplete = PluginPackage.Read(Path.Combine(fixture.Path, "plugin.json"));

        using var dependencyBytes = File.OpenRead(complete.ResolveFile(dependency + ".dll"));
        var hostCopy = AssemblyLoadContext.Default.LoadFromStream(dependencyBytes);
        Assert.Same(hostCopy, AssemblyLoadContext.Default.LoadFromAssemblyName(hostCopy.GetName()));

        var (unload, errorType, missingFile) = ReadDependency(incomplete);
        AssertCollected(unload);
        Assert.Equal(typeof(FileNotFoundException), errorType);
        Assert.Contains(dependency, missingFile, StringComparison.Ordinal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Unload, Type? ErrorType, string? MissingFile) ReadDependency(PluginPackage incomplete)
    {
        using var session = new PluginAssemblySession(incomplete, [typeof(IProbe).Assembly]);
        var probe = session.Create<IProbe>("main");
        try
        {
            var error = Record.Exception(() => { _ = probe.DependencyIdentity; });
            return (session.UnloadReference, error?.GetType(), (error as FileNotFoundException)?.FileName ?? error?.Message);
        }
        finally { probe.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] LoadBoth()
    {
        using var first = new PluginAssemblySession(Package("Managed1"), [typeof(IProbe).Assembly]);
        using var second = new PluginAssemblySession(Package("Managed2"), [typeof(IProbe).Assembly]);
        var one = first.Create<IProbe>("main");
        var two = second.Create<IProbe>("main");
        one.DependencyIdentity.Should().Be("private-1");
        two.DependencyIdentity.Should().Be("private-2");
        one.GetType().Assembly.GetName().Name.Should().Be(two.GetType().Assembly.GetName().Name);
        AssemblyLoadContext.GetLoadContext(one.GetType().Assembly).Should().NotBe(AssemblyLoadContext.GetLoadContext(two.GetType().Assembly));
        AssertWorkerStops(one);
        one.DisposeAsync().AsTask().GetAwaiter().GetResult();
        two.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return [first.UnloadReference, second.UnloadReference];
    }

    private static void AssertWorkerStops(IProbe probe)
    {
        var ticks = 0;
        probe.StartAsync(() => Interlocked.Increment(ref ticks)).GetAwaiter().GetResult();
        SpinWait.SpinUntil(() => Volatile.Read(ref ticks) >= 2, TimeSpan.FromSeconds(3)).Should().BeTrue();
        var beforeEvent = ticks;
        ProbeEvents.Raise();
        ticks.Should().BeGreaterThan(beforeEvent);
        probe.StopAsync().GetAwaiter().GetResult();
        var stopped = ticks;
        ProbeEvents.Raise();
        Thread.Sleep(60);
        ticks.Should().Be(stopped);
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("../../outside.dll")]
    public void ManifestCannotSelectAnAssemblyOutsideThePackage(string relativePath)
    {
        using var folder = new TemporaryFolder();
        var manifest = Path.Combine(folder.Path, "plugin.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new
        {
            id = "probe", version = "1.0.0", host_api = "1",
            modules = new[] { new { name = "main", assembly = relativePath, entry_type = "Probe" } }
        }));
        Action load = () => PluginPackage.Read(manifest);
        load.Should().Throw<InvalidDataException>();
    }

    internal static void AssertCollected(WeakReference reference)
    {
        for (var i = 0; reference.IsAlive && i < 20; i++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        }
        reference.IsAlive.Should().BeFalse("all plugin-owned objects, workers and subscriptions were released");
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "heron-plugin-tests", Guid.NewGuid().ToString("N"));
        public TemporaryFolder() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
