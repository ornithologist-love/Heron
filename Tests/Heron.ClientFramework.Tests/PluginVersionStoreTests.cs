using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Heron.ClientFramework.Plugins;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Anchor("Docs/client-framework.md")]
public sealed class PluginVersionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heron-plugin-store-tests", Guid.NewGuid().ToString("N"));
    private readonly PluginVersionStore _store;
    public PluginVersionStoreTests() { Directory.CreateDirectory(_root); _store = new(Path.Combine(_root, "store")); }
    private (string Path, string Hash) Archive(string version = "1.0.0", string? maliciousPath = null)
    {
        var path = Path.Combine(_root, Guid.NewGuid() + ".zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open()))
                writer.Write(JsonSerializer.Serialize(new PluginManifest { Id = "sample", Version = version, HostApi = "1", Modules = [new("Main", "main.dll", "Main")] },
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
            using var dll = new StreamWriter(zip.CreateEntry(maliciousPath ?? "main.dll").Open());
            dll.Write("fixture");
        }
        return (path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("../escape.dll")]
    [InlineData("/escape.dll")]
    [InlineData("C:/escape.dll")]
    public async Task UnsafePathOrChecksumCannotPublishAPackage(string? path)
    {
        var archive = Archive(maliciousPath: path);
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.InstallArchiveAsync(archive.Path, path is null ? new string('0', 64) : archive.Hash));
        Assert.Empty(_store.InstalledPackages());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedTrialRestoresTheLastHealthySelectionOrBuiltins(bool hasHealthyVersion)
    {
        var first = Archive();
        var installed = await _store.InstallArchiveAsync(first.Path, first.Hash);
        _store.Stage(new("full", "1", [new("sample", "1.0.0")]), [installed]);
        Assert.Equal("1.0.0", Assert.Single(_store.BeginStartup()).Version);
        if (hasHealthyVersion)
        {
            _store.MarkHealthy();
            var update = Archive("1.1.0");
            var candidate = await _store.InstallArchiveAsync(update.Path, update.Hash);
            _store.Stage(new("full", "1", [new("sample", "1.1.0")]), [installed, candidate]);
            Assert.Equal("1.1.0", Assert.Single(_store.BeginStartup()).Version);
        }

        var restarted = new PluginVersionStore(Path.Combine(_root, "store"));
        var restored = restarted.BeginStartup();
        if (hasHealthyVersion) Assert.Equal("1.0.0", Assert.Single(restored).Version);
        else Assert.Empty(restored);
        Assert.Null(restarted.ReadState().Pending);
        Assert.Equal(hasHealthyVersion, restarted.ReadState().HasActive);
        restarted.ResetToBuiltin();
        Assert.False(restarted.ReadState().HasActive);
        Assert.Equal(hasHealthyVersion ? 2 : 1, restarted.InstalledPackages().Count());
    }

    [Fact]
    public async Task StopFailurePreservesPendingWhileStartFailureRejectsIt()
    {
        var first = Archive("1.0.0");
        var second = Archive("2.0.0");
        var v1 = await _store.InstallArchiveAsync(first.Path, first.Hash);
        var v2 = await _store.InstallArchiveAsync(second.Path, second.Hash);
        _store.Stage(new("full", "1", [new("sample", "1.0.0")]), [v1]);
        _store.BeginStartup();
        _store.MarkHealthy();

        _store.Stage(new("full", "1", [new("sample", "2.0.0")]), [v1, v2]);
        await Assert.ThrowsAsync<PluginStopFailedException>(() => _store.TryActivatePendingAsync((_, _) =>
            Task.FromException<bool>(new PluginStopFailedException("sample", new IOException("stop blocked")))));
        var afterStopFailure = _store.ReadState();
        Assert.False(afterStopFailure.Booting);
        Assert.Equal("2.0.0", Assert.Single(afterStopFailure.Pending!).Version);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.TryActivatePendingAsync((_, _) =>
            Task.FromException<bool>(new InvalidOperationException("candidate start failed"))));
        var afterStartFailure = _store.ReadState();
        Assert.False(afterStartFailure.Booting);
        Assert.Null(afterStartFailure.Pending);
        Assert.Equal("1.0.0", Assert.Single(afterStartFailure.Active).Version);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
