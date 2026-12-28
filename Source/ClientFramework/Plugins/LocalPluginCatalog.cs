using System.Text.Json;

namespace Heron.ClientFramework.Plugins;

public sealed record LocalPluginSelection(PluginPackage[] Packages, PluginResolution Resolution);

/// <summary>Supplement an assembled host without loading plugin code or changing its bundled packages.</summary>
public sealed class LocalPluginCatalog(PluginVersionStore store, IReadOnlyList<PluginPackage> bundled,
    PluginResolution bundledResolution, string hostApi, IEnumerable<string>? reservedIds = null)
{
    private readonly HashSet<string> _reservedIds = bundled.Select(package => package.Manifest.Id)
        .Concat(reservedIds ?? [])
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly PluginPackage[] _selectedBundle = bundled
        .Where(package => bundledResolution.LoadOrder.Any(manifest => manifest.Id == package.Manifest.Id)).ToArray();

    public async Task<PluginManifest> StageAsync(string archivePath, string? reservedIdPrefix = null)
    {
        var installed = await store.InstallAndStageLocalAsync(archivePath, (candidate, current) =>
        {
            if (_reservedIds.Contains(candidate.Manifest.Id))
                throw new InvalidDataException((reservedIdPrefix ?? "This plugin ID is reserved by the bundled plugins: ") + candidate.Manifest.Id);
            var active = ReadPackages(current, []);
            var required = SelectCompatible(active, [], []).Resolution.LoadOrder
                .Select(manifest => manifest.Id).Where(id => !_reservedIds.Contains(id))
                .Append(candidate.Manifest.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var local = active.Where(package => !string.Equals(package.Manifest.Id, candidate.Manifest.Id, StringComparison.OrdinalIgnoreCase))
                .Append(candidate).ToArray();
            return SelectCompatible(local, required, []).Resolution.LoadOrder
                .Where(manifest => !_reservedIds.Contains(manifest.Id))
                .Select(manifest => new PluginLockEntry(manifest.Id, manifest.Version)).ToArray();
        });
        return installed.Manifest;
    }

    /// <summary>A trial must resolve in full; an already active selection can recover independent compatible packages.</summary>
    public LocalPluginSelection ResolveTrial(IEnumerable<PluginLockEntry> pins) => Resolve(ReadPackages(pins));

    public LocalPluginSelection ResolveActive(IEnumerable<PluginLockEntry> pins, List<string> failures) =>
        SelectCompatible(ReadPackages(pins, failures), [], failures);

    private PluginPackage[] ReadPackages(IEnumerable<PluginLockEntry> pins, List<string>? failures = null)
    {
        var packages = new List<PluginPackage>();
        foreach (var pin in pins.Where(pin => !_reservedIds.Contains(pin.Id)))
        {
            try { packages.Add(store.ReadInstalledVersion(pin)); }
            catch (Exception error) when (failures != null && IsRecoveryError(error)) { failures.Add(error.Message); }
        }
        return packages.ToArray();
    }

    private LocalPluginSelection SelectCompatible(PluginPackage[] local, string[] required, List<string> failures)
    {
        try { return Resolve(local); }
        catch (InvalidDataException) { }

        // A host upgrade can invalidate one add-on without invalidating independent add-ons.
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

    private LocalPluginSelection Resolve(PluginPackage[] local, IEnumerable<string>? localRoots = null)
    {
        if (local.Length == 0) return new(bundled.ToArray(), bundledResolution);
        var packages = _selectedBundle.Concat(local).ToArray();
        var manifests = packages.Select(package => package.Manifest).ToArray();
        var roots = localRoots == null ? manifests.Select(manifest => manifest.Id)
            : _selectedBundle.Select(package => package.Manifest.Id).Concat(localRoots);
        return new(packages, PluginDependencyGraph.Resolve(manifests, roots, hostApi));
    }

    private static bool IsRecoveryError(Exception error) => error is InvalidDataException or InvalidOperationException
        or IOException or UnauthorizedAccessException or JsonException or ArgumentException;
}
