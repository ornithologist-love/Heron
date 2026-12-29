using System.Text.Json;
using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

/// <summary>
///     The consumer's file filter decides what an assembly copies and what its cache validates; its fingerprint
///     takes part in reuse, so changing the rules cannot reuse an output assembled under the old ones.
/// </summary>
[Anchor("Docs/client-framework.md#packaging-policy-and-atomic-delivery")]
public sealed class PluginFileFilterTests
{
    [Fact]
    [Anchor("Docs/client-framework.md#host-interface-identity")]
    public void AssemblyCacheTracksFileFilterAndHostApiWithoutReusingStaleLocks()
    {
        var root = Path.Combine(Path.GetTempPath(), "heron-file-filter-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "package");
        var output = Path.Combine(root, "output");
        var stampPath = Path.Combine(output, ".plugin-assembly.fingerprint");
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "plugins/Managed1");
            foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(source, Path.GetRelativePath(fixture, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
            foreach (var rid in new[] { "any", "win", "win-x64", "win-x86", "osx-u", "osx-arm64", "linux-x64", "linux-arm64" })
            {
                var native = Directory.CreateDirectory(Path.Combine(source, "runtimes", rid, "native"));
                File.WriteAllText(Path.Combine(native.FullName, "probe.bin"), rid);
            }
            var package = PluginPackage.Read(Path.Combine(source, "plugin.json"));
            var edition = new PluginEdition("fixture", [package.Manifest.Id]);

            string Assemble(string platform, params string[] expected)
            {
                var filter = PlatformRuntimeFileFilter.ForPlatform(platform);
                PluginEditionAssemblyCache.Assemble(edition, [package], output, filter);
                var files = Directory.EnumerateFiles(output, "probe.bin", SearchOption.AllDirectories);
                Assert.Equal(expected.Order(), files.Select(File.ReadAllText).Order());
                return File.ReadAllText(stampPath);
            }

            var windows = Assemble("Win64", "any", "win", "win-x64");
            Assert.Equal(windows, Assemble("Win64", "any", "win", "win-x64"));
            var mac = Assemble("Mac", "any", "osx-u", "osx-arm64");
            Assert.NotEqual(windows, mac);
            var linux = Assemble("Linux", "any", "linux-x64", "linux-arm64");
            Assert.NotEqual(mac, linux);

            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
            var lockPath = Path.Combine(output, "plugins.lock.json");
            PluginEditionLock ReadLock() => JsonSerializer.Deserialize<PluginEditionLock>(File.ReadAllText(lockPath), json)!;
            var previous = ReadLock() with { HostApi = "1" };
            var legacy = JsonSerializer.Deserialize<PluginEditionLock>(JsonSerializer.Serialize(previous, json), json)!;
            Assert.True(PluginHostApiVersion.Parse("1.2").Supports(PluginHostApiVersion.Parse(legacy.HostApi)));
            var current = PluginEditionAssemblyCache.Assemble(edition, [package], output,
                PlatformRuntimeFileFilter.ForPlatform("Linux"), "1.2");
            Assert.Equal("1.2", current.HostApi);
            Assert.Equal(current.HostApi, ReadLock().HostApi);
            Assert.NotEqual(linux, File.ReadAllText(stampPath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
