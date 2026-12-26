using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Heron.ClientFramework.Plugins;
using Heron.ClientFramework.Runtime;
using Xunit;

namespace Heron.ClientFramework.Tests;

/// <summary>Startup selection rules of the product-neutral plugin host.</summary>
[Anchor("Docs/client-framework.md")]
public sealed class PluginHostStartupTests : IDisposable
{
    private const string HostApi = "1";
    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heron-plugin-host-tests", Guid.NewGuid().ToString("N"));
    private readonly PluginVersionStore _store;

    public PluginHostStartupTests()
    {
        Directory.CreateDirectory(_root);
        _store = new PluginVersionStore(Path.Combine(_root, "store"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static PluginManifest Manifest(string id, string version) =>
        new() { Id = id, Version = version, HostApi = HostApi, Modules = [new("Main", "main.dll", "Main")] };

    private PluginPackage Bundled(string id, string version)
    {
        var directory = Path.Combine(_root, "builtin", id, version);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "plugin.json");
        File.WriteAllText(path, JsonSerializer.Serialize(Manifest(id, version), ManifestJson));
        File.WriteAllText(Path.Combine(directory, "main.dll"), "fixture");
        return PluginPackage.Read(path);
    }

    private async Task<PluginPackage> InstallAsync(string id, string version)
    {
        var archive = Path.Combine(_root, Guid.NewGuid() + ".zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open()))
                writer.Write(JsonSerializer.Serialize(Manifest(id, version), ManifestJson));
            using var dll = new StreamWriter(zip.CreateEntry("main.dll").Open());
            dll.Write("fixture");
        }
        return await _store.InstallArchiveAsync(archive, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))));
    }

    private void Activate(params PluginPackage[] packages)
    {
        _store.Stage(new PluginEditionLock("full", HostApi,
            packages.Select(p => new PluginLockEntry(p.Manifest.Id, p.Manifest.Version)).ToArray()), packages);
        _store.BeginStartup();
        _store.MarkHealthy();
    }

    private static string[] Selected(ClientPluginStartupSelection selection) =>
        selection.Packages.Select(p => $"{p.Manifest.Id}@{p.Manifest.Version}").Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Without_a_version_group_the_bundled_packages_start()
    {
        var bundled = Bundled("sample", "1.0.0");
        var selection = ClientPluginHostCore.SelectStartup([bundled], new PluginEdition("full", ["sample"]),
            _store, HostApi, bundledOnlyPlatform: null, followShippedEdition: false);
        Assert.Equal(new[] { "sample@1.0.0" }, Selected(selection));
        Assert.Null(selection.RecoveryMessage);
    }

    [Fact]
    public async Task A_healthy_installed_group_overrides_the_bundled_packages()
    {
        var bundled = Bundled("sample", "1.0.0");
        Activate(await InstallAsync("sample", "1.1.0"));
        var selection = ClientPluginHostCore.SelectStartup([bundled], new PluginEdition("full", ["sample"]),
            _store, HostApi, bundledOnlyPlatform: null, followShippedEdition: false);
        Assert.Equal(new[] { "sample@1.1.0" }, Selected(selection));
    }

    [Fact]
    public async Task An_unresolvable_override_falls_back_to_bundled_packages_and_resets_the_store()
    {
        var bundled = Bundled("sample", "1.0.0");
        Activate(await InstallAsync("sample", "1.1.0"));
        Directory.Delete(Path.Combine(_root, "store", "versions"), true); // the pinned version is gone

        var selection = ClientPluginHostCore.SelectStartup([bundled], new PluginEdition("full", ["sample"]),
            _store, HostApi, bundledOnlyPlatform: null, followShippedEdition: false,
            new ClientPluginHostText { RecoveredPrefix = "recovered: " });

        Assert.Equal(new[] { "sample@1.0.0" }, Selected(selection));
        Assert.StartsWith("recovered: ", selection.RecoveryMessage);
        Assert.False(_store.ReadState().HasActive);
    }

    [Fact]
    public async Task Following_the_shipped_edition_drops_foreign_plugins_and_raises_older_pins()
    {
        var bundled = Bundled("sample", "1.2.0");
        Activate(await InstallAsync("sample", "1.0.0"), await InstallAsync("extra", "1.0.0"));
        var edition = new PluginEdition("agent", ["sample"]);

        var followed = ClientPluginHostCore.SelectStartup([bundled], edition, _store, HostApi,
            bundledOnlyPlatform: null, followShippedEdition: true);
        Assert.Equal(new[] { "sample@1.2.0" }, Selected(followed));
    }

    [Fact]
    public async Task Without_following_the_edition_the_installed_group_is_kept()
    {
        var bundled = Bundled("sample", "1.2.0");
        Activate(await InstallAsync("sample", "1.0.0"), await InstallAsync("extra", "1.0.0"));

        var selection = ClientPluginHostCore.SelectStartup([bundled], new PluginEdition("full", ["sample"]),
            _store, HostApi, bundledOnlyPlatform: null, followShippedEdition: false);
        Assert.Equal(new[] { "extra@1.0.0", "sample@1.0.0" }, Selected(selection));
    }

    [Fact]
    public async Task A_bundled_only_platform_ignores_installed_overrides()
    {
        var bundled = Bundled("sample", "1.0.0");
        Activate(await InstallAsync("sample", "1.1.0"));
        var edition = new PluginEdition("full", ["sample"]) { PlatformAllowList = ["Win64", "Mac"] };

        var selection = ClientPluginHostCore.SelectStartup([bundled], edition, _store, HostApi,
            bundledOnlyPlatform: "Mac", followShippedEdition: false);
        Assert.Equal(new[] { "sample@1.0.0" }, Selected(selection));
        Assert.True(_store.ReadState().HasActive, "a bundled-only platform never rewrites the installed group");
    }

    [Fact]
    [Anchor("Docs/client-framework.md#local-plugin-import")]
    public async Task Local_import_always_keeps_the_shipped_edition_and_reserves_unselected_bundle_ids()
    {
        var stock = LocalFixture("sample.stock", "1.0.0");
        var unselected = LocalFixture("sample.reserved", "1.0.0");
        var addon = LocalFixture("sample.addon", "1.0.0") with { Dependencies = [new(stock.Id, ">=1.0.0 <2.0.0")] };
        var independent = LocalFixture("sample.independent", "1.0.0");
        AssembleFixtures(stock, unselected);
        var oldStore = new PluginVersionStore(Path.Combine(_root, "user", "full"));
        var legacyArchive = WriteArchive(stock with { Version = "9.0.0" });
        await oldStore.InstallAndStageAsync([new(legacyArchive, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(legacyArchive))))], [], HostApi);
        oldStore.BeginStartup();
        oldStore.MarkHealthy();

        await using (var first = await StartLocalHost())
        {
            Assert.Equal(stock.Version, Assert.Single(first.Status).Version);
            await Assert.ThrowsAsync<InvalidDataException>(() => first.ImportLocalPluginAsync(WriteArchive(unselected)));
            Assert.Equal(addon.Id, (await first.ImportLocalPluginAsync(WriteArchive(addon))).Id);
            Assert.DoesNotContain(first.Status, status => status.Id == addon.Id);
        }

        var upgraded = stock with { Version = "1.1.0" };
        AssembleFixtures(upgraded, unselected);
        await using (var restarted = await StartLocalHost())
        {
            Assert.Null(restarted.Error);
            Assert.Contains(restarted.Status, status => status.Id == stock.Id && status.Version == upgraded.Version);
            Assert.Contains(restarted.Status, status => status.Id == addon.Id && status.State == PluginState.Discovered);
            await restarted.ImportLocalPluginAsync(WriteArchive(independent));
        }
        await using (var activated = await StartLocalHost())
            Assert.Null(activated.Error);

        AssembleFixtures(stock with { Version = "2.0.0" }, unselected);
        var compatible = addon with { Version = "1.1.0", Dependencies = [new(stock.Id, ">=2.0.0")] };
        await using (var recovered = await StartLocalHost())
        {
            Assert.NotNull(recovered.RecoveryMessage);
            Assert.Contains(recovered.Status, status => status.Id == independent.Id && status.State == PluginState.Discovered);
            Assert.DoesNotContain(recovered.Status, status => status.Id == addon.Id);
            Assert.Equal(compatible.Version, (await recovered.ImportLocalPluginAsync(WriteArchive(compatible))).Version);
        }
        await using var updated = await StartLocalHost();
        Assert.Null(updated.Error);
        Assert.Contains(updated.Status, status => status.Id == addon.Id && status.Version == compatible.Version && status.State == PluginState.Discovered);
    }

    [Fact]
    [Anchor("Docs/client-framework.md#local-plugin-import")]
    public async Task A_failed_local_trial_rolls_back_to_the_healthy_group()
    {
        var stock = LocalFixture("sample.stock", "1.0.0");
        var addon = LocalFixture("sample.addon", "1.0.0");
        var broken = addon with { Version = "1.1.0", Modules = [addon.Modules[0] with { Load = "startup" }] };
        AssembleFixtures(stock);
        await using (var first = await StartLocalHost())
            await first.ImportLocalPluginAsync(WriteArchive(addon));
        await using (var healthy = await StartLocalHost())
        {
            Assert.Null(healthy.Error);
            await healthy.ImportLocalPluginAsync(WriteArchive(broken));
        }
        await using (var trial = await StartLocalHost())
        {
            Assert.NotNull(trial.Error);
            Assert.Contains(trial.Status, status => status.Id == stock.Id && status.State == PluginState.Discovered);
        }

        await using var recovered = await StartLocalHost();
        Assert.Null(recovered.Error);
        Assert.NotNull(recovered.RecoveryMessage);
        Assert.Contains(recovered.Status, status => status.Id == addon.Id && status.Version == addon.Version && status.State == PluginState.Discovered);
    }

    private string AppDirectory => Path.Combine(_root, "app");
    private static PluginManifest LocalFixture(string id, string version) => new()
    {
        Id = id, Version = version, HostApi = HostApi,
        Modules = [new("Main", "main.dll", "Main", Load: "on_demand")],
    };

    private void AssembleFixtures(PluginManifest primary, params PluginManifest[] others)
    {
        foreach (var manifest in others.Prepend(primary))
        {
            var path = Path.Combine(AppDirectory, "plugins", "builtin", manifest.Id);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, manifest.Modules[0].Assembly), "fixture");
            File.WriteAllText(Path.Combine(path, "plugin.json"), JsonSerializer.Serialize(manifest, ManifestJson));
        }
        var edition = new PluginEdition("full", [primary.Id]) { TargetPlatform = "Win64" };
        File.WriteAllText(Path.Combine(AppDirectory, "edition.json"), edition.ToJson());
        var policy = new PluginHostPolicy(HostApi, [], []);
        File.WriteAllText(Path.Combine(AppDirectory, "host-api.json"), JsonSerializer.Serialize(policy, ManifestJson));
    }

    private string WriteArchive(PluginManifest manifest)
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open()))
            writer.Write(JsonSerializer.Serialize(manifest, ManifestJson));
        using var dll = new StreamWriter(zip.CreateEntry(manifest.Modules[0].Assembly).Open());
        dll.Write("fixture");
        return path;
    }

    private async Task<ClientPluginHostCore> StartLocalHost()
    {
        var host = new ClientPluginHostCore(new ClientPluginHostOptions
        {
            BaseDirectory = AppDirectory,
            PluginsRoot = Path.Combine(_root, "user"),
            BundledOnlyPlatform = "Win64",
            AllowLocalPlugins = true,
        }, new ClientPluginRegistry(), _ => new Dictionary<Type, object>());
        await host.InitializeAsync();
        return host;
    }

    [Fact]
    public void HostPolicySharesNativeLibrariesWithoutLoadingThemAsManagedAssemblies()
    {
        var dir = Path.Combine(_root, "native-policy");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "heron_syntax.dll"), [1, 2, 3, 4]);
        var policyPath = Path.Combine(dir, "host-api.json");
        File.WriteAllText(policyPath, """
            {
              "host_api": "4.3",
              "shared_assemblies": ["Heron.ClientControls"],
              "shared_prefixes": ["Avalonia"],
              "shared_native_libraries": ["heron_syntax"]
            }
            """);

        var policy = PluginHostPolicy.Read(policyPath);

        Assert.True(policy.IsShared("heron_syntax.dll"));
        Assert.True(policy.IsShared("libheron_syntax.dylib"));
        Assert.True(policy.IsShared("libheron_syntax.so"));
        Assert.False(policy.IsShared("other_native.dll"));
        Assert.Empty(policy.LoadSharedAssemblies(dir));
    }
}
