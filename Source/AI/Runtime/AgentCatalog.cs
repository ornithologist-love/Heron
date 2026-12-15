using System.Text.Json;
using System.Text.RegularExpressions;
using Heron.AI.Workflow;

// Only the host can register executable graph factories. A plugin contributes data, never code.
internal sealed class AgentCatalog
{
    public Dictionary<string, AgentRoleDefinition> Roles { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, AgentGraphDefinition> Graphs { get; } = new(StringComparer.Ordinal);

    private readonly HashSet<string> _builtIn;
    public bool IsBuiltIn(string name) => _builtIn.Contains(name);
    public bool IsHost(string name) => IsBuiltIn(name) && Roles[name].Writable;

    public AgentCatalog(Headless? config, IEnumerable<AgentGraphDefinition>? graphs)
    {
        Add(new("manager", "Coordinate the task and answer the user.", AgentAccess.WorkspaceWrite));
        Add(new("researcher", "Investigate the assigned question and report evidence."));
        Add(new("reviewer", "Check assumptions and identify errors or missing evidence."));
        Add(new("implementer", "Implement the requested changes within the granted workspace permissions.", AgentAccess.WorkspaceWrite));
        _builtIn = new(Roles.Keys, StringComparer.Ordinal);
        if (config != null)
        {
            var file = Environment.GetEnvironmentVariable("HERON_MAF_ROLES") ?? Path.Combine(config.State, "agent-roles.json");
            if (File.Exists(file) || Environment.GetEnvironmentVariable("HERON_MAF_ROLES") != null)
                Load(File.ReadAllBytes(file), false);
            foreach (var path in config.PluginRoles) Load(File.ReadAllBytes(path), true);
        }
        foreach (var graph in graphs ?? [])
        {
            if (!Valid(graph.Name) || Roles.ContainsKey(graph.Name) || !Graphs.TryAdd(graph.Name, graph))
                throw new InvalidDataException("Invalid or duplicate graph agent.");
        }
    }

    private static bool Valid(string name) => name != null && Regex.IsMatch(name, @"\A[a-z][a-z0-9_-]{0,63}\z");

    public static void ValidatePlugin(byte[] bytes) => new AgentCatalog(null, null).Load(bytes, true);

    private void Load(byte[] bytes, bool plugin)
    {
        foreach (var role in JsonSerializer.Deserialize<AgentRoleDefinition[]>(bytes, Bridge.Json) ?? throw new InvalidDataException("Missing agent definitions."))
        {
            if (plugin && (role.Writable || role.Model != null))
                throw new InvalidDataException("Plugin roles must use the current model and read-only access.");
            if (role.MutexRules?.Any(rule => rule == null || string.IsNullOrWhiteSpace(rule.Key) || rule.MaxConcurrency < 1) == true)
                throw new InvalidDataException("Invalid role resource rule.");
            if (!plugin && IsBuiltIn(role.Name) && role.Instructions == null && role.MutexRules != null)
                Roles[role.Name] = Roles[role.Name] with { MutexRules = role.MutexRules };
            else Add(role);
        }
    }

    private void Add(AgentRoleDefinition role)
    {
        if (!Valid(role.Name) || string.IsNullOrWhiteSpace(role.Instructions) || !Enum.IsDefined(role.Access) ||
            role.TokenQuota <= 0 || role.Model != null && string.IsNullOrWhiteSpace(role.Model) ||
            role.AllowedTools?.Any(string.IsNullOrWhiteSpace) == true || !Roles.TryAdd(role.Name, role))
            throw new InvalidDataException("Invalid or duplicate agent role.");
    }
}
