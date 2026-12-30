namespace Heron.ClientFramework.Plugins;

public sealed class PluginAssemblyPlan
{
    internal PluginEdition Edition { get; }
    internal PluginEditionLock Lock { get; }
    public IReadOnlyList<PluginPackage> Selected { get; }
    internal PluginPackage[] Candidates { get; }

    public PluginAssemblyPlan(PluginEdition edition, IEnumerable<PluginPackage> candidates, string hostAPI)
    {
        Edition = edition.ForPlatform(edition.TargetPlatform ?? PluginEdition.CurrentPlatform);
        Candidates = candidates.ToArray();
        Lock = PluginEditionLock.Resolve(Edition, Candidates, hostAPI);
        Selected = Array.AsReadOnly(PluginVersionStore.Select(Lock.Plugins, Candidates).ToArray());
    }
}
