using System.Text.Json;
using Heron.ClientFramework.Plugins;

namespace Heron.ClientFramework.Runtime;

internal sealed class ClientLocalPlugins(PluginVersionStore store, ClientPluginStartupSelection bundled,
    IReadOnlySet<string> bundledIds, string hostApi, ClientPluginHostText text)
{
    private readonly PluginPackage[] _bundledPackages = bundled.Packages
        .Where(package => bundled.Resolution.LoadOrder.Any(manifest => manifest.Id == package.Manifest.Id)).ToArray();

    public bool HasTrial { get; private set; }

    public ClientPluginStartupSelection SelectStartup()
    {
        try
        {
            var state = store.ReadState();
            if (state.Pending == null) return SelectActive(state.Active);
            var pins = store.BeginStartup();
            if (state.Booting) return SelectActive(pins, text.LocalTrialFailed);
            try
            {
                var selected = Resolve(ReadPackages(pins));
                HasTrial = true;
                return selected;
            }
            catch (Exception error) when (IsRecoveryError(error))
            {
                store.RejectPending();
                return SelectActive(state.Active, text.LocalRecoveryPrefix + error.Message);
            }
        }
        catch (Exception error) when (IsRecoveryError(error))
        {
            return bundled with { RecoveryMessage = text.LocalRecoveryPrefix + error.Message };
        }
    }

    public async Task<PluginManifest> ImportAsync(string archivePath)
    {
        var installed = await store.InstallAndStageLocalAsync(archivePath, (candidate, current) =>
        {
            if (bundledIds.Contains(candidate.Manifest.Id))
                throw new InvalidDataException(text.BundledPluginIdPrefix + candidate.Manifest.Id);
            var active = ReadPackages(current, []);
            var required = SelectCompatible(active, [], []).Resolution.LoadOrder
                .Select(manifest => manifest.Id).Where(id => !bundledIds.Contains(id))
                .Append(candidate.Manifest.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var local = active.Where(package => package.Manifest.Id != candidate.Manifest.Id).Append(candidate).ToArray();
            return SelectCompatible(local, required, []).Resolution.LoadOrder
                .Where(manifest => !bundledIds.Contains(manifest.Id))
                .Select(manifest => new PluginLockEntry(manifest.Id, manifest.Version)).ToArray();
        });
        return installed.Manifest;
    }

    private ClientPluginStartupSelection SelectActive(PluginLockEntry[] pins, string? recovery = null)
    {
        var failures = new List<string>();
        var selected = SelectCompatible(ReadPackages(pins, failures), [], failures);
        if (failures.Count > 0)
        {
            var details = text.LocalRecoveryPrefix + string.Join(" ", failures);
            recovery = recovery == null ? details : recovery + " " + details;
        }
        return selected with { RecoveryMessage = recovery };
    }

    private PluginPackage[] ReadPackages(IEnumerable<PluginLockEntry> pins, List<string>? failures = null)
    {
        var packages = new List<PluginPackage>();
        foreach (var pin in pins.Where(pin => !bundledIds.Contains(pin.Id)))
        {
            try { packages.Add(store.ReadInstalledVersion(pin)); }
            catch (Exception error) when (failures != null && IsRecoveryError(error)) { failures.Add(error.Message); }
        }
        return packages.ToArray();
    }

    private ClientPluginStartupSelection SelectCompatible(PluginPackage[] local, string[] required, List<string> failures)
    {
        try { return Resolve(local); }
        catch (InvalidDataException) { }

        // An incompatible active add-on must not prevent independent add-ons from starting after a host upgrade.
        var roots = required.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = Resolve(local, roots);
        foreach (var package in local)
        {
            var id = package.Manifest.Id;
            if (selected.Resolution.LoadOrder.Any(manifest => manifest.Id == id)) continue;
            try
            {
                selected = Resolve(local, roots.Append(id));
                roots.Add(id);
            }
            catch (InvalidDataException error) { failures.Add(error.Message); }
        }
        return selected;
    }

    private ClientPluginStartupSelection Resolve(PluginPackage[] local, IEnumerable<string>? localRoots = null)
    {
        if (local.Length == 0) return bundled;
        var packages = _bundledPackages.Concat(local).ToArray();
        var manifests = packages.Select(package => package.Manifest).ToArray();
        var roots = localRoots == null ? manifests.Select(manifest => manifest.Id)
            : _bundledPackages.Select(package => package.Manifest.Id).Concat(localRoots);
        return new(packages, PluginDependencyGraph.Resolve(manifests, roots, hostApi), null);
    }

    private static bool IsRecoveryError(Exception error) => error is InvalidDataException or InvalidOperationException
        or IOException or UnauthorizedAccessException or JsonException or ArgumentException;
}
