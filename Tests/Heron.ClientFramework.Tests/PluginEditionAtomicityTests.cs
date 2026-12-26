using System.Reflection;
using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed class PluginEditionAtomicityTests
{
    private const string Payload = "payload.bin";

    [WindowsFact]
    [Anchor("Docs/client-framework.md#packaging-policy-and-atomic-delivery")]
    public async Task ProductSwitchSurvivesBriefFileContention()
    {
        using var fixture = new FrameworkTestDirectory();
        var package = WritePackage(fixture.Path, "fixture.rename", "old");
        var host = CreateHost(fixture.Path);
        var destination = Path.Combine(fixture.Path, "delivery");
        var edition = new PluginEdition("rename", [package.Manifest.Id]);
        ClientProductAssembler.Assemble(edition, host, [package], destination);
        var installed = InstalledPayload(destination, package);
        File.WriteAllText(package.ResolveFile(Payload), "new");
        using var held = File.OpenRead(installed);
        var release = Task.Run(async () =>
        {
            await Task.Delay(150);
            held.Dispose();
        });
        try { ClientProductAssembler.Assemble(edition, host, [package], destination); }
        finally { await release; }
        Assert.Equal("new", File.ReadAllText(installed));
    }

    [WindowsFact]
    [Anchor("Docs/client-framework.md#packaging-policy-and-atomic-delivery")]
    public void FailedFinalSwitchRestoresTheEntirePreviousEdition()
    {
        using var fixture = new FrameworkTestDirectory();
        var previous = WritePackage(fixture.Path, "fixture.previous", "previous payload");
        var replacement = WritePackage(fixture.Path, "fixture.replacement", "replacement payload");
        var destination = Path.Combine(fixture.Path, "delivery");
        PluginEditionAssembler.Assemble(new PluginEdition("previous", [previous.Manifest.Id]), [previous], destination);
        var before = ReadDelivery(destination);
        Assert.Contains("edition.json", before.Keys);
        Assert.Contains("plugins.lock.json", before.Keys);
        Assert.Contains(Path.GetRelativePath(destination, InstalledPayload(destination, previous)), before.Keys);

        var existingDirectories = Directory.GetDirectories(fixture.Path);
        string stagingDirectory;
        using (var blocker = new StagedLockBlocker(fixture.Path, existingDirectories))
        {
            var error = Assert.Throws<IOException>(() => PluginEditionAssembler.Assemble(
                new PluginEdition("replacement", [replacement.Manifest.Id]), [replacement], destination, blocker));
            // The staged lock can be written but cannot be moved while the handle denies delete sharing.
            Assert.Equal(unchecked((int)0x80070020), error.HResult);
            Assert.Contains(replacement.Manifest.Id, File.ReadAllText(blocker.LockPath!));
            stagingDirectory = Path.GetDirectoryName(blocker.LockPath)!;
        }

        var after = ReadDelivery(destination);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before)
            Assert.Equal(bytes, after[path]);
        Assert.False(Directory.Exists(Path.GetDirectoryName(InstalledPayload(destination, replacement))));
        Assert.Equal(existingDirectories.Order(), Directory.EnumerateDirectories(fixture.Path)
            .Where(path => path != stagingDirectory).Order());
    }

    [Fact]
    [Anchor("Docs/client-plugins.md#规则")]
    public void CopyRejectsASharedDllWithADifferentAssemblyIdentity()
    {
        const string sharedName = "Heron.ClientFramework.PluginProbe.Private";
        using var fixture = new FrameworkTestDirectory();
        var package = WritePackage(fixture.Path, "fixture.shared", "payload");
        var host = CreateHost(fixture.Path, sharedName);
        var pluginDll = package.ResolveFile(sharedName + ".dll");
        var hostDll = Path.Combine(host, sharedName + ".dll");
        File.Copy(ProbeDll("Managed1"), pluginDll);
        File.Copy(ProbeDll("Managed2"), hostDll);
        var pluginIdentity = AssemblyName.GetAssemblyName(pluginDll);
        var hostIdentity = AssemblyName.GetAssemblyName(hostDll);
        Assert.Equal(hostIdentity.Name, pluginIdentity.Name);
        Assert.NotEqual(hostIdentity.Version, pluginIdentity.Version);

        var error = Assert.Throws<InvalidDataException>(() => PluginEditionPackaging.Copy(
            new PluginEdition("shared", [package.Manifest.Id]).ForPlatform("Win64"), [package], Path.Combine(fixture.Path, "delivery"),
            hostDirectory: host));
        Assert.Contains(pluginIdentity.FullName, error.Message, StringComparison.Ordinal);
        Assert.Contains(hostIdentity.FullName, error.Message, StringComparison.Ordinal);

        static string ProbeDll(string fixtureName) => Path.Combine(AppContext.BaseDirectory, "plugins", fixtureName, sharedName + ".dll");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Anchor("Docs/client-framework.md#packaging-policy-and-atomic-delivery")]
    public void ProductAssemblyChecksPayloadBytesEvenWhenSizeAndMtimeMatch(bool changeInput)
    {
        using var fixture = new FrameworkTestDirectory();
        const string original = "before";
        const string changed = "after!";
        var package = WritePackage(fixture.Path, "fixture.fingerprint", original);
        var host = CreateHost(fixture.Path);
        var destination = Path.Combine(fixture.Path, "delivery");
        var edition = new PluginEdition("fingerprint", [package.Manifest.Id]).ForPlatform("Win64");
        var sourcePayload = package.ResolveFile(Payload);
        var installedPayload = InstalledPayload(destination, package);
        // Fix the source timestamp before the first assembly so both cases are independent of wall-clock time.
        File.SetLastWriteTimeUtc(sourcePayload, new DateTime(2020, 1, 2, 3, 4, 0, DateTimeKind.Utc));
        ClientProductAssembler.Assemble(edition, host, [package], destination);
        Assert.Equal(original, File.ReadAllText(installedPayload));

        var edited = changeInput ? sourcePayload : installedPayload;
        var stamp = File.GetLastWriteTimeUtc(edited);
        var length = new FileInfo(edited).Length;
        File.WriteAllText(edited, changed);
        File.SetLastWriteTimeUtc(edited, stamp);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(edited));
        Assert.Equal(length, new FileInfo(edited).Length);

        ClientProductAssembler.Assemble(edition, host, [package], destination);

        Assert.Equal(changeInput ? changed : original, File.ReadAllText(installedPayload));
    }

    private static PluginPackage WritePackage(string root, string id, string payload)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        var manifest = Path.Combine(directory, "plugin.json");
        File.WriteAllText(manifest, $$"""
            {"id":"{{id}}","version":"1.0.0","host_api":"1",
             "modules":[{"name":"main","assembly":"{{Payload}}","entry_type":"Fixture"}]}
            """);
        File.WriteAllText(Path.Combine(directory, Payload), payload);
        return PluginPackage.Read(manifest);
    }

    private static string CreateHost(string root, string? sharedName = null)
    {
        var host = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
        var shared = sharedName == null ? "" : $"\"{sharedName}\"";
        File.WriteAllText(Path.Combine(host, "host-api.json"),
            $$"""{"host_api":"1","shared_assemblies":[{{shared}}],"shared_prefixes":[]}""");
        return host;
    }

    private static string InstalledPayload(string destination, PluginPackage package) =>
        Path.Combine(destination, "plugins", "builtin", package.Manifest.Id, package.Manifest.Version, Payload);

    private static Dictionary<string, byte[]> ReadDelivery(string destination) =>
        Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(destination, file), File.ReadAllBytes);

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows file delete sharing semantics.";
        }
    }

    private sealed class StagedLockBlocker(string parent, string[] existingDirectories) : IPluginFileFilter, IDisposable
    {
        private FileStream? _handle;
        public string? LockPath { get; private set; }
        public string Fingerprint => "staged-lock-blocker";

        public bool Include(string relativePath)
        {
            if (_handle == null)
            {
                var stage = Assert.Single(Directory.EnumerateDirectories(parent).Except(existingDirectories));
                LockPath = Path.Combine(stage, "plugins.lock.json");
                File.WriteAllBytes(LockPath, []);
                _handle = File.Open(LockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            return true;
        }

        public void Dispose() => _handle?.Dispose();
    }
}

internal sealed class FrameworkTestDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("heron-contract-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
