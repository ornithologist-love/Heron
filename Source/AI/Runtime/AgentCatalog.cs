using System.Text.Json;
using System.Text.RegularExpressions;
using Heron.AI.Workflow;

// Only the host can register executable graph factories. A plugin contributes data, never code.
internal sealed class AgentCatalog
{
    public Dictionary<string, AgentDefinition> Roles { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, AgentGraphDefinition> Graphs { get; } = new(StringComparer.Ordinal);

    private readonly HashSet<string> _builtIn;
    public bool IsBuiltIn(string name) => _builtIn.Contains(name);
    public bool IsHost(string name) => IsBuiltIn(name) && Roles[name].Writable;

    public IReadOnlyDictionary<string, ChannelModel> Routes { get; }
    public string? RouteID(string name) => Routes.GetValueOrDefault(name)?.ID ?? Roles[name].Model;
    public bool WorkerOnly(string name) => Roles[name].Lifetime == AgentLifetime.Ephemeral || Routes.ContainsKey(name);

    public AgentCatalog(Headless? config, IEnumerable<AgentGraphDefinition>? graphs, ChannelModel[]? channels = null)
    {
        Add(new("manager", "Coordinate the task and answer the user.", AgentAccess.WorkspaceWrite));
        Add(new("researcher", "Investigate the assigned question and report evidence."));
        Add(new("reviewer", "Check assumptions and identify errors or missing evidence."));
        Add(new("implementer", "Complete the assigned task within the granted permissions. Report the result and any remaining gaps.", AgentAccess.WorkspaceWrite));
        _builtIn = new(Roles.Keys, StringComparer.Ordinal);
        if (config != null)
        {
            var file = RoleFile(config.State);
            if (File.Exists(file) || Environment.GetEnvironmentVariable("HERON_MAF_ROLES") != null)
                Load(File.ReadAllBytes(file), false);
            foreach (var path in config.PluginRoles) Load(File.ReadAllBytes(path), true);
        }
        Routes = BindRoutes(channels ?? []);
        foreach (var graph in graphs ?? [])
        {
            if (!Valid(graph.Name) || Roles.ContainsKey(graph.Name) || !Graphs.TryAdd(graph.Name, graph))
                throw new InvalidDataException("Invalid or duplicate graph agent.");
        }
    }

    // Bind only to routes the host made available for this turn. Never fall back to another account.
    private Dictionary<string, ChannelModel> BindRoutes(ChannelModel[] channels)
    {
        var result = new Dictionary<string, ChannelModel>(StringComparer.Ordinal);
        foreach (var role in Roles.Values)
        {
            if (role.Execution is not { } execution || execution.Provider == null && execution.External == null) continue;
            var matches = channels.Where(c => !c.Gateway && (execution.External != null
                ? c.Agent is { Protocol: "acp" or "codex" } peer && peer.ID == execution.External
                : c.Agent == null && c.Provider.ID == execution.Provider && c.Provider.Model == role.Model)).Take(2).ToArray();
            if (matches.Length == 1) result.Add(role.Name, matches[0]);
        }
        return result;
    }

    private static bool Valid(string name) => name != null && Regex.IsMatch(name, @"\A[a-z][a-z0-9_-]{0,63}\z");

    public static string RoleFile(string state) =>
        Environment.GetEnvironmentVariable("HERON_MAF_ROLES") ?? Path.Combine(state, "agent-roles.json");

    public static AgentCatalog Preview(byte[] definitions, IEnumerable<string> plugins)
    {
        var catalog = new AgentCatalog(null, AgentGraphRegistry.Snapshot());
        catalog.Load(definitions, false);
        foreach (var plugin in plugins) catalog.Load(File.ReadAllBytes(plugin), true);
        if (catalog.Graphs.Keys.Any(catalog.Roles.ContainsKey))
            throw new InvalidDataException("Duplicate graph agent.");
        return catalog;
    }

    public static void ValidatePlugin(byte[] bytes) => new AgentCatalog(null, null).Load(bytes, true);

    private void Load(byte[] bytes, bool plugin)
    {
        foreach (var role in JsonSerializer.Deserialize<AgentDefinition[]>(bytes, Bridge.Json) ?? throw new InvalidDataException("Missing agent definitions."))
        {
            if (plugin && (role.Writable || role.Model != null || role.Execution != null || role.Delegates != null))
                throw new InvalidDataException("Plugin roles must use the current model and read-only access.");
            if (role.MutexRules?.Any(rule => rule == null || string.IsNullOrWhiteSpace(rule.Key) || rule.MaxConcurrency < 1) == true)
                throw new InvalidDataException("Invalid role resource rule.");
            if (!plugin && IsBuiltIn(role.Name) && role.Instructions == null && role.MutexRules != null)
                Roles[role.Name] = Roles[role.Name] with { MutexRules = role.MutexRules };
            else Add(role);
        }
    }

    private void Add(AgentDefinition role)
    {
        if (!Valid(role.Name) || string.IsNullOrWhiteSpace(role.Instructions) || !Enum.IsDefined(role.Access) ||
            role.TokenQuota <= 0 || role.Model != null && string.IsNullOrWhiteSpace(role.Model) ||
            !Enum.IsDefined(role.Lifetime) ||
            role.Execution?.ReasoningEffort is not (null or "minimal" or "low" or "medium" or "high" or "xhigh" or "max") ||
            role.Execution?.Provider is { } provider && (string.IsNullOrWhiteSpace(provider) || role.Model == null) ||
            role.Execution?.External is { } executor && (string.IsNullOrWhiteSpace(executor) || role.Model != null ||
                role.AllowedTools != null || role.Skills != null || role.Delegates != null) ||
            role.Delegates?.Any(n => !Valid(n)) == true || role.Skills?.Any(string.IsNullOrWhiteSpace) == true ||
            role.AllowedTools?.Any(string.IsNullOrWhiteSpace) == true || !Roles.TryAdd(role.Name, role))
            throw new InvalidDataException("Invalid or duplicate agent role.");
    }
}
