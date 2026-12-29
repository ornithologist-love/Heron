using System.Text.Json;
using Heron.ClientFramework.Plugins;

namespace Heron.ClientFramework.Runtime;

internal sealed class ClientLocalPlugins(PluginVersionStore store, ClientPluginStartupSelection bundled,
    IEnumerable<string> bundledIds, string hostApi, ClientPluginHostText text)
{
    private readonly LocalPluginCatalog _catalog = new(store, bundled.Packages, bundled.Resolution, hostApi, bundledIds);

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
                var selected = _catalog.ResolveTrial(pins);
                HasTrial = true;
                return new(selected.Packages, selected.Resolution, null);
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

    public LocalPluginSelection ResolveTrial(IEnumerable<PluginLockEntry> pins) => _catalog.ResolveTrial(pins);

    public Task<PluginManifest> ImportAsync(string archivePath) => _catalog.StageAsync(archivePath, text.BundledPluginIdPrefix);

    private ClientPluginStartupSelection SelectActive(PluginLockEntry[] pins, string? recovery = null)
    {
        var failures = new List<string>();
        var selected = _catalog.ResolveActive(pins, failures);
        if (failures.Count > 0)
        {
            var details = text.LocalRecoveryPrefix + string.Join(" ", failures);
            recovery = recovery == null ? details : recovery + " " + details;
        }
        return new(selected.Packages, selected.Resolution, recovery);
    }

    private static bool IsRecoveryError(Exception error) => error is InvalidDataException or InvalidOperationException
        or IOException or UnauthorizedAccessException or JsonException or ArgumentException;
}
